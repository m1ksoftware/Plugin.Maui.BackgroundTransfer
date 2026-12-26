// --------------------------------------------------------------------------------------------------------------------
// File:        AndroidTransferPlatform.cs
// Project:     Plugin.Maui.BackgroundTransfer
// Created:     2026-12-12
// Author:      Michele Nucci
//
// Copyright (c) 2026 Michele Nucci
// SPDX-License-Identifier: Apache-2.0
//
// Licensed under the Apache License, Version 2.0 (the "License"); you may not use this file except in compliance
// with the License. You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software distributed under the License is distributed
// on an "AS IS" BASIS, WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied. See the License for
// the specific language governing permissions and limitations under the License.
// --------------------------------------------------------------------------------------------------------------------

using Android.Content;
using AndroidX.Work;
using Microsoft.Extensions.Logging;
using Plugin.Maui.BackgroundTransfer.Core;

namespace Plugin.Maui.BackgroundTransfer.Platforms.Android;

/// <summary>
/// The transfers on Android: the managed engine run by WorkManager (<see cref="TransferWorker"/>), in the foreground
/// while it moves bytes, started again by the system after the process dies, when the network comes back or when a
/// pause after a failure is over.
/// </summary>
/// <remarks>
/// One worker at a time runs the loop: a worker that starts while another one is still ending (replaced, stopped) waits
/// for it. The end of the time of the transfers that wait for the network is checked by a work of its own, without the
/// network constraint, so they fail on time also when the network does not come back.
/// </remarks>
internal sealed class AndroidTransferPlatform : ITransferPlatform
{
	/// <summary>
	/// The name of the unique work of the queue.
	/// </summary>
	internal const string WorkName = "plugin.maui.backgroundtransfer.queue";

	/// <summary>
	/// The name of the unique work that checks the end of the waits for the network.
	/// </summary>
	internal const string ExpiryWorkName = "plugin.maui.backgroundtransfer.expiry";

	/// <summary>
	/// The tag of the works that wait for a network that is not metered: WorkManager stops them when it goes away, also
	/// with transfers that may use another one.
	/// </summary>
	private const string UnmeteredTag = "plugin.maui.backgroundtransfer.unmetered";

	/// <summary>
	/// The longest wait of a worker for the one before it to end.
	/// </summary>
	private static readonly TimeSpan LoopWait = TimeSpan.FromMinutes(1);

	/// <summary>
	/// The lock of the state of the workers.
	/// </summary>
	private readonly object gate = new();

	/// <summary>
	/// Lets one worker at a time run the loop.
	/// </summary>
	private readonly SemaphoreSlim loopLock = new(1, 1);

	/// <summary>
	/// The options.
	/// </summary>
	private readonly BackgroundTransferOptions options;

	/// <summary>
	/// The engine.
	/// </summary>
	private readonly ManagedTransferRunner runner;

	/// <summary>
	/// The network.
	/// </summary>
	private readonly MauiNetworkStatus network = new();

	/// <summary>
	/// The log.
	/// </summary>
	private readonly ILogger logger;

	/// <summary>
	/// The coordinator, once started.
	/// </summary>
	private TransferCoordinator? coordinator;

	/// <summary>
	/// The loop, once started.
	/// </summary>
	private ManagedTransferLoop? loop;

	/// <summary>
	/// The workers of this process that run or are about to run the loop.
	/// </summary>
	private int activeWorkers;

	/// <summary>
	/// Whether something was enqueued while a worker was running.
	/// </summary>
	private bool kickPending;

	/// <summary>
	/// Initializes a new instance of the <see cref="AndroidTransferPlatform"/> class.
	/// </summary>
	/// <param name="options">The options.</param>
	/// <param name="logger">The log.</param>
	public AndroidTransferPlatform(BackgroundTransferOptions options, ILogger logger)
	{
		this.options = options;
		this.logger = logger;
		this.runner = new ManagedTransferRunner(null, options, TimeProvider.System);
	}

	/// <summary>
	/// Gets a value indicating whether the attempts die with the process: yes, the worker starts them again.
	/// </summary>
	public bool AttemptsDieWithProcess => true;

	/// <summary>
	/// Gets the options.
	/// </summary>
	internal BackgroundTransferOptions Options => this.options;

	/// <summary>
	/// Starts following the transfers.
	/// </summary>
	/// <param name="coordinator">The coordinator.</param>
	public void Start(TransferCoordinator coordinator)
	{
		this.coordinator = coordinator;
		this.loop = new ManagedTransferLoop(coordinator, this.runner, this.network, TimeProvider.System);
	}

	/// <summary>
	/// Something may start: the worker running wakes up; otherwise one is enqueued now, in place of a run that waits (for
	/// a pause or the network, perhaps of transfers that are not in the queue anymore). The signal at the start of the
	/// process keeps the work already enqueued (e.g. the one that is starting the process).
	/// </summary>
	/// <param name="atStart">Whether it is the signal of the start of the process.</param>
	public void Kick(bool atStart = false)
	{
		lock (this.gate)
		{
			if (this.activeWorkers > 0)
			{
				this.kickPending = true;
				this.loop?.Wake();
				return;
			}
		}

		this.Schedule(WorkName, null, false, atStart ? ExistingWorkPolicy.Keep! : ExistingWorkPolicy.Replace!);
	}

	/// <summary>
	/// Stops the attempt of a transfer.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="keepPartial">Whether a download keeps what it received.</param>
	/// <returns>A task that completes when stopped.</returns>
	public Task StopAttemptAsync(string id, bool keepPartial) => this.loop?.StopAsync(id) ?? Task.CompletedTask;

	/// <summary>
	/// A worker starts: from now the signals wake it instead of enqueueing a new work (also the first one, given while the
	/// coordinator starts inside the worker).
	/// </summary>
	/// <returns>The presence of the worker, released when it ends.</returns>
	internal IDisposable EnterWorker()
	{
		lock (this.gate)
		{
			this.activeWorkers++;
		}

		return new WorkerLease(this);
	}

	/// <summary>
	/// Runs the transfers in a worker until nothing can start now (the outcomes handed to the app), then enqueues the next
	/// run: when the network comes back, or when the next pause is over.
	/// </summary>
	/// <param name="worker">The worker.</param>
	/// <param name="lease">The presence of the worker (<see cref="EnterWorker"/>), released when it decides to end.</param>
	/// <param name="stopToken">Stopped by WorkManager (constraints, time, cancel).</param>
	/// <returns><see langword="false"/> when the worker before did not end in time (WorkManager tries again).</returns>
	internal bool RunWorker(TransferWorker worker, IDisposable lease, CancellationToken stopToken)
	{
		if (this.coordinator == null || this.loop == null)
		{
			// Another thread is starting the coordinator now: WorkManager tries again
			return false;
		}

		try
		{
			if (!this.loopLock.Wait(LoopWait, stopToken))
			{
				this.logger.LogWarning("The previous work of the transfers did not end in time");
				return false;
			}
		}
		catch (OperationCanceledException)
		{
			return true;
		}

		var notifications = new TransferWorkerNotifications(worker, this.coordinator, this.options, this.logger);
		LoopExit exit = new(false, null, null);
		try
		{
			notifications.Start();
			while (true)
			{
				lock (this.gate)
				{
					this.kickPending = false;
				}

				exit = this.loop.RunAsync(stopToken, true).GetAwaiter().GetResult();

				// The outcomes reach the app before the work ends: the process may be frozen or closed after it
				this.coordinator.WaitForDeliveriesAsync(TransferCoordinator.DeliveryTimeout + TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
				lock (this.gate)
				{
					if (!this.kickPending || stopToken.IsCancellationRequested)
					{
						// Released under the lock: a signal from now enqueues a new work
						lease.Dispose();
						break;
					}
				}
			}
		}
		finally
		{
			notifications.Stop();
			this.loopLock.Release();
		}

		if (!stopToken.IsCancellationRequested)
		{
			this.ScheduleNext(exit);
		}
		else if (worker.Tags?.Contains(UnmeteredTag) == true && this.coordinator.GetPending().Any(p => p.Request.AllowMeteredNetwork))
		{
			// WorkManager would run it again only with a network that is not metered: a transfer enqueued meanwhile may
			// use another one
			this.Schedule(WorkName, null, !this.network.IsAvailable(true), ExistingWorkPolicy.Replace!);
		}

		// Otherwise stopped by the system: WorkManager runs the work again (constraints, quota)

		return true;
	}

	/// <summary>
	/// Releases the presence of a worker.
	/// </summary>
	private void LeaveWorker()
	{
		lock (this.gate)
		{
			this.activeWorkers = Math.Max(0, this.activeWorkers - 1);
		}
	}

	/// <summary>
	/// Enqueues the next run after a worker: without a network it waits for it (WorkManager starts it when the network
	/// comes back, also with the process dead), at the earliest when the next pause is over; the end of the waits for the
	/// network is checked by a run of its own, at its time, with or without a network.
	/// </summary>
	/// <param name="exit">Why the loop ended.</param>
	private void ScheduleNext(LoopExit exit)
	{
		if (this.coordinator == null || this.coordinator.GetPending().Count == 0)
		{
			return;
		}

		DateTimeOffset now = DateTimeOffset.UtcNow;
		bool needsNetwork = exit.WaitingForNetwork || !this.network.IsAvailable(true);
		if (needsNetwork)
		{
			this.Schedule(WorkName, exit.NextRetryAt - now, true, ExistingWorkPolicy.AppendOrReplace!);
			if (exit.NextExpiry is DateTimeOffset expiry)
			{
				this.Schedule(ExpiryWorkName, expiry - now, false, ExistingWorkPolicy.Replace!);
			}
		}
		else
		{
			DateTimeOffset? next = exit.NextRetryAt is DateTimeOffset retry && (exit.NextExpiry == null || retry < exit.NextExpiry) ? retry : exit.NextExpiry;
			if (next != null)
			{
				this.Schedule(WorkName, next - now, false, ExistingWorkPolicy.AppendOrReplace!);
			}
		}
	}

	/// <summary>
	/// Enqueues a run of the worker.
	/// </summary>
	/// <param name="name">The name of the unique work.</param>
	/// <param name="delay">When at the earliest, or <see langword="null"/> for now.</param>
	/// <param name="needsNetwork">Whether it waits for a network.</param>
	/// <param name="policy">What happens to a run already enqueued.</param>
	private void Schedule(string name, TimeSpan? delay, bool needsNetwork, ExistingWorkPolicy policy)
	{
		try
		{
			// The network only for the transfers that wait for it: a metered one when one of them may use it
			bool anyMetered = this.coordinator?.GetPending().Any(p => p.Request.AllowMeteredNetwork) ?? true;
			var constraints = new Constraints.Builder()
				.SetRequiredNetworkType(needsNetwork ? (anyMetered ? NetworkType.Connected! : NetworkType.Unmetered!) : NetworkType.NotRequired!)
				.Build();
			var builder = new OneTimeWorkRequest.Builder(typeof(TransferWorker))
				.SetConstraints(constraints)
				.SetBackoffCriteria(BackoffPolicy.Exponential!, TimeSpan.FromSeconds(30))
				.AddTag(WorkName);
			if (needsNetwork && !anyMetered)
			{
				builder.AddTag(UnmeteredTag);
			}

			if (delay is TimeSpan wait && wait > TimeSpan.Zero)
			{
				builder.SetInitialDelay(wait);
			}

			Context context = global::Android.App.Application.Context;
			WorkManager.GetInstance(context).EnqueueUniqueWork(name, policy, (OneTimeWorkRequest)builder.Build());
		}
		catch (Exception exception) when (exception is Java.Lang.Exception or InvalidOperationException)
		{
			this.logger.LogError(exception, "The work of the transfers could not be enqueued");
		}
	}

	/// <summary>
	/// The presence of a worker, released once.
	/// </summary>
	/// <param name="owner">The platform.</param>
	private sealed class WorkerLease(AndroidTransferPlatform owner) : IDisposable
	{
		/// <summary>
		/// Whether released.
		/// </summary>
		private int released;

		/// <summary>
		/// Releases the presence (once).
		/// </summary>
		public void Dispose()
		{
			if (Interlocked.Exchange(ref this.released, 1) == 0)
			{
				owner.LeaveWorker();
			}
		}
	}
}
