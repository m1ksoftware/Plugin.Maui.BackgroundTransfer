// --------------------------------------------------------------------------------------------------------------------
// File:        ManagedTransferLoop.cs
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

namespace Plugin.Maui.BackgroundTransfer.Core;

/// <summary>
/// Runs the transfers of the coordinator with the managed engine: at most
/// <see cref="BackgroundTransferOptions.MaxConcurrentTransfers"/> at a time, each when the network allows it and its
/// pause after a failure is over.
/// </summary>
/// <remarks>
/// On Android it runs inside the work of WorkManager (in the foreground) and ends when nothing can start now, telling
/// when to run again; on the other platforms it runs in the process for as long as the app.
/// </remarks>
internal sealed class ManagedTransferLoop
{
	/// <summary>
	/// The longest wait between two checks (time of the waits for the network, missed signals).
	/// </summary>
	private static readonly TimeSpan MaxIdleWait = TimeSpan.FromSeconds(30);

	/// <summary>
	/// The coordinator.
	/// </summary>
	private readonly TransferCoordinator coordinator;

	/// <summary>
	/// The engine.
	/// </summary>
	private readonly ManagedTransferRunner runner;

	/// <summary>
	/// The network.
	/// </summary>
	private readonly INetworkStatus network;

	/// <summary>
	/// The clock.
	/// </summary>
	private readonly TimeProvider time;

	/// <summary>
	/// The attempts running, by id, with what stops them.
	/// </summary>
	private readonly Dictionary<string, (Task Task, CancellationTokenSource Stop)> running = new(StringComparer.Ordinal);

	/// <summary>
	/// The lock of the attempts running.
	/// </summary>
	private readonly object gate = new();

	/// <summary>
	/// Wakes the loop up.
	/// </summary>
	private readonly SemaphoreSlim signal = new(0);

	/// <summary>
	/// Initializes a new instance of the <see cref="ManagedTransferLoop"/> class.
	/// </summary>
	/// <param name="coordinator">The coordinator.</param>
	/// <param name="runner">The engine.</param>
	/// <param name="network">The network.</param>
	/// <param name="time">The clock.</param>
	public ManagedTransferLoop(TransferCoordinator coordinator, ManagedTransferRunner runner, INetworkStatus network, TimeProvider time)
	{
		this.coordinator = coordinator;
		this.runner = runner;
		this.network = network;
		this.time = time;
		this.network.Changed += (_, _) => this.Wake();
	}

	/// <summary>
	/// Gets the number of attempts running.
	/// </summary>
	public int RunningCount
	{
		get
		{
			lock (this.gate)
			{
				return this.running.Count;
			}
		}
	}

	/// <summary>
	/// Wakes the loop up: something may start.
	/// </summary>
	public void Wake()
	{
		if (this.signal.CurrentCount == 0)
		{
			this.signal.Release();
		}
	}

	/// <summary>
	/// Stops the attempt of a transfer.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <returns>A task that completes when the attempt stopped.</returns>
	public async Task StopAsync(string id)
	{
		Task? task = null;
		lock (this.gate)
		{
			if (this.running.TryGetValue(id, out var attempt))
			{
				attempt.Stop.Cancel();
				task = attempt.Task;
			}
		}

		if (task != null)
		{
			await task.ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Runs the transfers.
	/// </summary>
	/// <param name="stopToken">Stops the loop and its attempts (they start again later, not counted).</param>
	/// <param name="exitWhenIdle">Whether to end when nothing runs and nothing can start now.</param>
	/// <returns>Why it ended: a transfer waits for the network, or the next time something can start.</returns>
	public async Task<LoopExit> RunAsync(CancellationToken stopToken, bool exitWhenIdle)
	{
		try
		{
			while (!stopToken.IsCancellationRequested)
			{
				this.QueueThoseWithNetwork();
				this.coordinator.ExpireWaiting();
				bool waitingForNetwork = this.StartWhatCan(stopToken);
				DateTimeOffset? wake = this.coordinator.NextWakeUp();
				if (exitWhenIdle && this.RunningCount == 0 && !this.HasStartableNow())
				{
					return new LoopExit(waitingForNetwork, this.coordinator.NextRetryAt(), this.coordinator.NextExpiry());
				}

				TimeSpan wait = MaxIdleWait;
				bool full = this.RunningCount >= Math.Max(1, this.coordinator.Options.MaxConcurrentTransfers);
				if (wake is DateTimeOffset at && !(full && at <= this.time.GetUtcNow()))
				{
					// A pause over with every place taken is not waited for: the attempt that ends wakes the loop
					TimeSpan until = at - this.time.GetUtcNow();
					wait = until < TimeSpan.Zero ? TimeSpan.Zero : (until < wait ? until : wait);
				}

				Task[] attempts;
				lock (this.gate)
				{
					attempts = [.. this.running.Values.Select(r => r.Task)];
				}

				using var waitStop = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
				Task signalled = this.signal.WaitAsync(waitStop.Token);
				Task timeout = Task.Delay(wait, this.time, waitStop.Token);
				await Task.WhenAny([signalled, timeout, .. attempts]).ConfigureAwait(false);
				await waitStop.CancelAsync().ConfigureAwait(false);
				try
				{
					await Task.WhenAll(signalled, timeout).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					// The waits not chosen
				}
			}
		}
		finally
		{
			// The attempts stopped with the loop start again later
			Task[] left;
			lock (this.gate)
			{
				foreach (var attempt in this.running.Values)
				{
					attempt.Stop.Cancel();
				}

				left = [.. this.running.Values.Select(r => r.Task)];
			}

			await Task.WhenAll(left).ConfigureAwait(false);
		}

		return new LoopExit(false, this.coordinator.NextRetryAt(), this.coordinator.NextExpiry());
	}

	/// <summary>
	/// Puts back in the queue the transfers that waited for a network they have now, also without a free place: they do
	/// not expire for a network that came back.
	/// </summary>
	private void QueueThoseWithNetwork()
	{
		var available = new NetworkNow(this.network);
		foreach ((string id, bool allowMetered) in this.coordinator.GetWaitingForNetwork())
		{
			if (available.For(allowMetered))
			{
				this.coordinator.ClearWaitingForNetwork(id);
			}
		}
	}

	/// <summary>
	/// Starts the transfers that can start now, within the free places.
	/// </summary>
	/// <param name="stopToken">Stops the loop.</param>
	/// <returns><see langword="true"/> when a transfer waits for the network.</returns>
	private bool StartWhatCan(CancellationToken stopToken)
	{
		bool waiting = false;
		if (this.RunningCount >= Math.Max(1, this.coordinator.Options.MaxConcurrentTransfers))
		{
			// Every place taken: a long queue is not read at each change
			return false;
		}

		var available = new NetworkNow(this.network);
		DateTimeOffset now = this.time.GetUtcNow();
		foreach (PendingTransfer transfer in this.coordinator.GetPending())
		{
			lock (this.gate)
			{
				if (this.running.ContainsKey(transfer.Id) || transfer.Renewing)
				{
					continue;
				}

				if (this.running.Count >= Math.Max(1, this.coordinator.Options.MaxConcurrentTransfers))
				{
					break;
				}
			}

			if (transfer.NextAttemptAt is DateTimeOffset at && at > now)
			{
				continue;
			}

			if (!available.For(transfer.Request.AllowMeteredNetwork))
			{
				this.coordinator.SetWaitingForNetwork(transfer.Id);
				waiting = true;
				continue;
			}

			if (transfer.NeedsAuthorization)
			{
				this.coordinator.StartRenewal(transfer.Id);
				continue;
			}

			if (!this.coordinator.TryBeginAttempt(transfer.Id, true))
			{
				continue;
			}

			var stop = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
			lock (this.gate)
			{
				this.running[transfer.Id] = (this.RunAttemptAsync(transfer, stop, stopToken), stop);
			}
		}

		return waiting;
	}

	/// <summary>
	/// Tells whether a transfer could start now (its pause over, a network it may use) or will as soon as its
	/// authorization is renewed.
	/// </summary>
	/// <returns><see langword="true"/> when one could.</returns>
	private bool HasStartableNow()
	{
		var available = new NetworkNow(this.network);
		DateTimeOffset now = this.time.GetUtcNow();
		return this.coordinator.GetPending().Any(t => t.Renewing ||
			((t.NextAttemptAt == null || t.NextAttemptAt <= now) && available.For(t.Request.AllowMeteredNetwork)));
	}

	/// <summary>
	/// Runs an attempt and reports how it ended.
	/// </summary>
	/// <param name="transfer">The transfer.</param>
	/// <param name="stop">Stops the attempt (pause, cancel, loop).</param>
	/// <param name="loopToken">Stops the loop.</param>
	/// <returns>A task that completes when the attempt ended.</returns>
	private async Task RunAttemptAsync(PendingTransfer transfer, CancellationTokenSource stop, CancellationToken loopToken)
	{
		await Task.Yield();
		try
		{
			lock (this.gate)
			{
				// Among the attempts running from here: a stop finds it
			}

			if (this.coordinator.StateOf(transfer.Id) != TransferState.Running)
			{
				// Paused, canceled or forgotten while it was starting
				return;
			}

			TransferOutcome outcome = await this.runner.RunAsync(
				transfer.Request,
				transfer.Files.Response,
				(bytes, total) => this.coordinator.ReportProgress(transfer.Id, bytes, total),
				stop.Token,
				() => this.coordinator.MarkRequestSent(transfer.Id),
				transfer.Upload,
				point => this.coordinator.SetUpload(transfer.Id, point)).ConfigureAwait(false);
			this.coordinator.CompleteAttempt(transfer.Id, outcome);
		}
		catch (OperationCanceledException) when (stop.IsCancellationRequested)
		{
			if (loopToken.IsCancellationRequested)
			{
				// A request sent entirely that cannot be repeated fails instead (the coordinator knows it was sent)
				this.coordinator.CompleteAttempt(transfer.Id, TransferOutcome.InterruptedBySystem("The background work was stopped."));
			}

			// Otherwise paused or canceled: the coordinator set the state already
		}
		catch (Exception exception)
		{
			this.coordinator.CompleteAttempt(transfer.Id, new TransferOutcome(null, null, new TransferError(TransferErrorKind.Unknown, exception.Message)));
		}
		finally
		{
			lock (this.gate)
			{
				this.running.Remove(transfer.Id);
			}

			stop.Dispose();
			this.Wake();
		}
	}

	/// <summary>
	/// The network during a turn of the loop: asked to the system at most once for each kind, not once for each transfer.
	/// </summary>
	/// <param name="network">The network.</param>
	private sealed class NetworkNow(INetworkStatus network)
	{
		/// <summary>
		/// Whether there is a network, a metered one included.
		/// </summary>
		private bool? any;

		/// <summary>
		/// Whether there is a network that is not metered.
		/// </summary>
		private bool? unmetered;

		/// <summary>
		/// Tells whether a transfer has a network.
		/// </summary>
		/// <param name="allowMetered">Whether it may use a metered one.</param>
		/// <returns><see langword="true"/> when it has.</returns>
		public bool For(bool allowMetered) => allowMetered ? this.any ??= network.IsAvailable(true) : this.unmetered ??= network.IsAvailable(false);
	}
}

/// <summary>
/// Why the loop ended.
/// </summary>
/// <param name="WaitingForNetwork">Whether a transfer waits for a network.</param>
/// <param name="NextRetryAt">When the next attempt after a pause can start, or <see langword="null"/>.</param>
/// <param name="NextExpiry">When the time of the first transfer waiting for the network ends (it fails then, with or
/// without a network), or <see langword="null"/>.</param>
internal sealed record LoopExit(bool WaitingForNetwork, DateTimeOffset? NextRetryAt, DateTimeOffset? NextExpiry);
