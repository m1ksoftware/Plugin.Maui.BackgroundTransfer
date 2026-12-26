// --------------------------------------------------------------------------------------------------------------------
// File:        TransferCoordinator.cs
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

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Plugin.Maui.BackgroundTransfer.Core;

/// <summary>
/// The transfers of the app, the same on every platform: the records, the states, the retries, the delivery of the
/// outcomes to the app (<see cref="ITransferHandler"/>), the events. The bytes are moved by a platform
/// (<see cref="ITransferPlatform"/>).
/// </summary>
internal sealed class TransferCoordinator : IBackgroundTransferManager
{
	/// <summary>
	/// The longest time the app may take to handle an outcome.
	/// </summary>
	internal static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(25);

	/// <summary>
	/// The times an outcome is handed to a handler that fails before it counts as delivered anyway.
	/// </summary>
	private const int MaxDeliveryAttempts = 3;

	/// <summary>
	/// The times the authorization of a transfer is renewed at most.
	/// </summary>
	private const int MaxAuthorizationRenewals = 3;

	/// <summary>
	/// The least time between two progress events of a transfer.
	/// </summary>
	private static readonly TimeSpan ProgressEventInterval = TimeSpan.FromMilliseconds(250);

	/// <summary>
	/// The least time between two saves of the progress of a transfer.
	/// </summary>
	private static readonly TimeSpan ProgressSaveInterval = TimeSpan.FromSeconds(3);

	/// <summary>
	/// The lock of the records.
	/// </summary>
	private readonly object gate = new();

	/// <summary>
	/// The records, by id.
	/// </summary>
	private readonly Dictionary<string, TransferRecord> records = new(StringComparer.Ordinal);

	/// <summary>
	/// The speed of the transfers running, by id.
	/// </summary>
	private readonly Dictionary<string, ProgressMeter> meters = new(StringComparer.Ordinal);

	/// <summary>
	/// The last progress event and save of the transfers, by id.
	/// </summary>
	private readonly Dictionary<string, (DateTimeOffset Event, DateTimeOffset Save, double Speed)> progressTimes = new(StringComparer.Ordinal);

	/// <summary>
	/// Who waits for the end of a transfer (by record: an id forgotten can be used again at once).
	/// </summary>
	private readonly Dictionary<TransferRecord, List<TaskCompletionSource<TransferResult>>> watchers = [];

	/// <summary>
	/// The deliveries in progress.
	/// </summary>
	private readonly HashSet<Task> deliveries = [];

	/// <summary>
	/// The transfers being delivered.
	/// </summary>
	private readonly HashSet<TransferRecord> delivering = [];

	/// <summary>
	/// When a delivery that failed may be tried again (in memory: a new process tries at once).
	/// </summary>
	private readonly Dictionary<TransferRecord, DateTimeOffset> deliveryRetryAt = [];

	/// <summary>
	/// The transfers whose authorization the app is renewing.
	/// </summary>
	private readonly HashSet<TransferRecord> renewing = [];

	/// <summary>
	/// One renewal at a time: the transfers refused together do not ask a token each.
	/// </summary>
	private readonly SemaphoreSlim renewalTurn = new(1, 1);

	/// <summary>
	/// The options.
	/// </summary>
	private readonly BackgroundTransferOptions options;

	/// <summary>
	/// The records on file.
	/// </summary>
	private readonly TransferStore store;

	/// <summary>
	/// The folders of the app.
	/// </summary>
	private readonly PathRoots roots;

	/// <summary>
	/// What moves the bytes.
	/// </summary>
	private readonly ITransferPlatform platform;

	/// <summary>
	/// Gives the handler of the app, when there is one.
	/// </summary>
	private readonly Func<ITransferHandler?> handler;

	/// <summary>
	/// Shows the notifications of the outcomes.
	/// </summary>
	private readonly ITransferNotifier notifier;

	/// <summary>
	/// The clock.
	/// </summary>
	private readonly TimeProvider time;

	/// <summary>
	/// The log.
	/// </summary>
	private readonly ILogger logger;

	/// <summary>
	/// The last order of enqueueing.
	/// </summary>
	private long sequence;

	/// <summary>
	/// Whether the records were read and the platform started.
	/// </summary>
	private bool started;

	/// <summary>
	/// Initializes a new instance of the <see cref="TransferCoordinator"/> class.
	/// </summary>
	/// <param name="options">The options.</param>
	/// <param name="store">The records on file.</param>
	/// <param name="roots">The folders of the app.</param>
	/// <param name="platform">What moves the bytes.</param>
	/// <param name="handler">Gives the handler of the app.</param>
	/// <param name="notifier">Shows the notifications of the outcomes.</param>
	/// <param name="time">The clock.</param>
	/// <param name="logger">The log, or <see langword="null"/>.</param>
	public TransferCoordinator(
		BackgroundTransferOptions options,
		TransferStore store,
		PathRoots roots,
		ITransferPlatform platform,
		Func<ITransferHandler?> handler,
		ITransferNotifier notifier,
		TimeProvider time,
		ILogger? logger = null)
	{
		this.options = options;
		this.store = store;
		this.roots = roots;
		this.platform = platform;
		this.handler = handler;
		this.notifier = notifier;
		this.time = time;
		this.logger = logger ?? NullLogger.Instance;
	}

	/// <inheritdoc/>
	public event EventHandler<TransferInfo>? TransferUpdated;

	/// <inheritdoc/>
	public event EventHandler<TransferResult>? TransferFinished;

	/// <summary>
	/// Gets the options.
	/// </summary>
	public BackgroundTransferOptions Options => this.options;

	/// <summary>
	/// Gets or sets the least time before a delivery that failed is tried again in the same process.
	/// </summary>
	internal TimeSpan DeliveryRetryDelay { get; set; } = TimeSpan.FromMinutes(1);

	/// <summary>
	/// Gets or sets the longest time the app may take to handle an outcome or to renew an authorization.
	/// </summary>
	internal TimeSpan HandlerTimeout { get; set; } = DeliveryTimeout;

	/// <summary>
	/// Reads the records and starts the platform (once), and delivers the outcomes not delivered yet (also those whose
	/// delivery failed, after <see cref="DeliveryRetryDelay"/>): called by every public method, at the start of the app
	/// and by the background work.
	/// </summary>
	public void EnsureStarted()
	{
		bool first;
		lock (this.gate)
		{
			first = !this.started;
			if (first)
			{
				this.started = true;
				this.LoadRecords();
			}
		}

		if (first)
		{
			this.platform.Start(this);
		}

		this.DeliverPending();
		if (first && this.HasPendingWork())
		{
			// Only with something to move: an empty queue starts no background work (and no notification)
			this.platform.Kick(true);
		}
	}

	/// <inheritdoc/>
	public async Task<TransferInfo> EnqueueAsync(TransferRequest request)
	{
		ArgumentNullException.ThrowIfNull(request);
		request.Validate();
		this.EnsureStarted();
		TransferInfo info;
		lock (this.gate)
		{
			if (this.records.ContainsKey(request.Id))
			{
				throw new InvalidOperationException($"A transfer with id '{request.Id}' is not forgotten yet.");
			}

			var record = new TransferRecord
			{
				Request = StoredRequest.From(request, this.roots),
				State = TransferState.Queued,
				Sequence = ++this.sequence,
				CreatedAt = this.time.GetUtcNow(),
			};
			// What another transfer left to resume the same file is not of this one (perhaps of another address)
			this.DeletePartialFiles(record);
			this.store.Save(record);
			this.records[record.Id] = record;
			info = this.ToInfo(record);
		}

		// Recorded; the rest reads the whole queue: not on the thread of the caller, often the one of the screen
		await Task.Run(() =>
		{
			this.Notify(this.TransferUpdated, info);
			this.platform.Kick();
		}).ConfigureAwait(false);
		return info;
	}

	/// <inheritdoc/>
	public async Task<bool> CancelAsync(string id)
	{
		this.EnsureStarted();
		TransferRecord? record;
		lock (this.gate)
		{
			if (!this.records.TryGetValue(id, out record) || record.State.IsFinished())
			{
				return false;
			}

			record.State = TransferState.Cancelled;
			record.FinishedAt = this.time.GetUtcNow();
			record.NextAttemptAt = null;
			this.SaveQuietly(record);
		}

		await this.platform.StopAttemptAsync(id, false).ConfigureAwait(false);
		this.DeletePartialFiles(record);
		this.Raise(record);
		this.StartDelivery(record);
		return true;
	}

	/// <inheritdoc/>
	public async Task<bool> PauseAsync(string id)
	{
		this.EnsureStarted();
		TransferRecord? record;
		lock (this.gate)
		{
			if (!this.records.TryGetValue(id, out record) || record.State.IsFinished() || record.State == TransferState.Paused)
			{
				return false;
			}

			record.State = TransferState.Paused;
			record.NextAttemptAt = null;
			this.SaveQuietly(record);
		}

		await this.platform.StopAttemptAsync(id, true).ConfigureAwait(false);
		this.Raise(record);
		return true;
	}

	/// <inheritdoc/>
	public Task<bool> ResumeAsync(string id)
	{
		this.EnsureStarted();
		TransferRecord? record;
		bool resumed;
		lock (this.gate)
		{
			if (!this.records.TryGetValue(id, out record) || record.State != TransferState.Paused)
			{
				return Task.FromResult(false);
			}

			TransferRequest request = this.RequestOf(record);
			resumed = !record.RequestSent || MaySendAgain(request, request.RetryPolicy ?? this.options.DefaultRetryPolicy);
			if (!resumed)
			{
				// Paused while waiting for the answer: the server may have done the work, as with a stop of the system
				record.State = TransferState.Failed;
				record.FinishedAt = this.time.GetUtcNow();
				record.Error = new TransferError(TransferErrorKind.Interrupted, "Paused while waiting for the answer; the whole request had been sent.", null, true);
				this.meters.Remove(id);
				TransferStore.TryDelete(this.FilesOf(record).Work);
				this.SaveQuietly(record);
			}
		}

		if (!resumed)
		{
			this.Raise(record);
			this.StartDelivery(record);
			return Task.FromResult(false);
		}

		lock (this.gate)
		{
			if (record.State != TransferState.Paused)
			{
				return Task.FromResult(false);
			}

			// A new window for the retries: the pause was the choice of the app
			record.State = TransferState.Queued;
			record.FirstStartedAt = null;
			record.Attempt = 0;
			record.AuthorizationRenewals = 0;
			record.AuthorizationFailures = 0;
			this.SaveQuietly(record);
		}

		this.Raise(record);
		this.platform.Kick();
		return Task.FromResult(true);
	}

	/// <inheritdoc/>
	public Task<TransferInfo?> GetAsync(string id)
	{
		this.EnsureStarted();
		lock (this.gate)
		{
			return Task.FromResult(this.records.TryGetValue(id, out TransferRecord? record) ? this.ToInfo(record) : null);
		}
	}

	/// <inheritdoc/>
	public Task<IReadOnlyList<TransferInfo>> GetAllAsync()
	{
		this.EnsureStarted();
		lock (this.gate)
		{
			return Task.FromResult<IReadOnlyList<TransferInfo>>([.. this.records.Values.OrderBy(r => r.Sequence).Select(this.ToInfo)]);
		}
	}

	/// <inheritdoc/>
	public async Task<TransferResult> WatchAsync(string id, CancellationToken cancellationToken = default)
	{
		this.EnsureStarted();
		TaskCompletionSource<TransferResult> waiter;
		lock (this.gate)
		{
			if (!this.records.TryGetValue(id, out TransferRecord? record))
			{
				throw new KeyNotFoundException($"There is no transfer with id '{id}'.");
			}

			if (record.State.IsFinished() && record.Delivered)
			{
				return this.ToResult(record);
			}

			waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
			if (!this.watchers.TryGetValue(record, out List<TaskCompletionSource<TransferResult>>? list))
			{
				this.watchers[record] = list = [];
			}

			list.Add(waiter);
		}

		using (cancellationToken.Register(() => waiter.TrySetCanceled(cancellationToken)))
		{
			return await waiter.Task.ConfigureAwait(false);
		}
	}

	/// <inheritdoc/>
	public async Task ForgetAsync(string id)
	{
		this.EnsureStarted();
		await this.CancelAsync(id).ConfigureAwait(false);
		List<TaskCompletionSource<TransferResult>>? waiting = null;
		TransferResult result;
		lock (this.gate)
		{
			if (!this.records.Remove(id, out TransferRecord? record))
			{
				return;
			}

			result = this.ToResult(record);
			this.meters.Remove(id);
			this.progressTimes.Remove(id);
			if (this.deliveryRetryAt.Remove(record) || !this.delivering.Contains(record))
			{
				// No delivery will tell them; one in progress does, at its end
				this.watchers.Remove(record, out waiting);
			}

			// Under the lock: the id, and so the names of the files, can be used again right after it
			this.store.Delete(id);
			this.DeletePartialFiles(record);
			if (record.Request.ResponseFile == null)
			{
				// The response of the library goes with the record; a response file of the app stays
				TransferStore.TryDelete(this.FilesOf(record).Response);
			}
		}

		Complete(waiting, result);
	}

	/// <summary>
	/// Waits for the deliveries and the renewals of authorization in progress (the background time of iOS ends after
	/// them).
	/// </summary>
	/// <param name="timeout">The longest wait.</param>
	/// <returns>A task that completes when they ended or the time passed.</returns>
	public async Task WaitForDeliveriesAsync(TimeSpan timeout)
	{
		Task limit = Task.Delay(timeout, this.time);
		while (!limit.IsCompleted)
		{
			// Again until none is left: a renewal of an authorization that fails starts a delivery
			Task[] pending;
			lock (this.gate)
			{
				pending = [.. this.deliveries.Where(d => !d.IsCompleted)];
			}

			if (pending.Length == 0)
			{
				return;
			}

			await Task.WhenAny(Task.WhenAll(pending), limit).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Gives the transfers that are not ended nor paused, in the order they were enqueued.
	/// </summary>
	/// <returns>The transfers.</returns>
	internal IReadOnlyList<PendingTransfer> GetPending()
	{
		lock (this.gate)
		{
			return [.. this.records.Values
				.Where(r => !r.State.IsFinished() && r.State != TransferState.Paused)
				.OrderBy(r => r.Sequence)
				.Select(this.ToPending)];
		}
	}

	/// <summary>
	/// Gives the transfers that wait for the network, and whether each may use a metered one.
	/// </summary>
	/// <returns>The transfers.</returns>
	internal IReadOnlyList<(string Id, bool AllowMetered)> GetWaitingForNetwork()
	{
		lock (this.gate)
		{
			return [.. this.records.Values.Where(r => r.State == TransferState.WaitingForNetwork).Select(r => (r.Id, r.Request.AllowMeteredNetwork))];
		}
	}

	/// <summary>
	/// Gives a transfer that is not ended nor paused.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <returns>The transfer, or <see langword="null"/>.</returns>
	internal PendingTransfer? FindPending(string id)
	{
		lock (this.gate)
		{
			return this.records.TryGetValue(id, out TransferRecord? record) && !record.State.IsFinished() && record.State != TransferState.Paused
				? this.ToPending(record)
				: null;
		}
	}

	/// <summary>
	/// Gets a value indicating whether some records could not be read (the device was locked).
	/// </summary>
	internal bool HasUnreadRecords => this.store.HasUnread;

	/// <summary>
	/// Tells whether a transfer is a resumable upload.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <returns><see langword="true"/> when it is.</returns>
	internal bool IsResumableUpload(string id)
	{
		lock (this.gate)
		{
			return this.records.TryGetValue(id, out TransferRecord? record) && record.Request.Resumable != null;
		}
	}

	/// <summary>
	/// Keeps where a resumable upload is, for the next attempts.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="point">The upload.</param>
	internal void SetUpload(string id, UploadPoint point)
	{
		lock (this.gate)
		{
			if (this.records.TryGetValue(id, out TransferRecord? record))
			{
				record.UploadUri = point.Uri?.AbsoluteUri;
				record.UploadSent = point.Sent;
				this.SaveQuietly(record);
			}
		}
	}

	/// <summary>
	/// Starts an attempt.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="running">Whether the bytes start moving now (managed loop) or when the system starts it (iOS).</param>
	/// <param name="raise">Whether to tell the app now (otherwise the platform calls <see cref="RaiseUpdated"/> later).</param>
	/// <param name="notBefore">When the system starts it at the earliest (the pause after a failure is left to it), or
	/// <see langword="null"/>.</param>
	/// <returns><see langword="true"/> when it may start; <see langword="false"/> when it ended, was paused or forgotten.</returns>
	internal bool TryBeginAttempt(string id, bool running, bool raise = true, DateTimeOffset? notBefore = null)
	{
		TransferRecord? record;
		lock (this.gate)
		{
			if (!this.records.TryGetValue(id, out record) || record.State.IsFinished() || record.State == TransferState.Paused)
			{
				return false;
			}

			DateTimeOffset now = this.time.GetUtcNow();
			record.Attempt++;
			if (running)
			{
				// A platform that queues the attempt itself (iOS) starts the time of the retries with the first bytes
				record.FirstStartedAt ??= now;
			}

			record.AttemptStartedAt = now;
			record.RequestSent = false;
			if (notBefore > now)
			{
				// The app still sees the pause and why
				record.NextAttemptAt = notBefore;
			}
			else
			{
				record.NextAttemptAt = null;
				record.Error = null;
			}

			// Those of the attempt before: a failure without an answer does not tell its status
			record.StatusCode = null;
			record.ResponseFile = null;
			record.State = running ? TransferState.Running : record.NextAttemptAt != null ? TransferState.Retrying : TransferState.Queued;
			record.BytesTransferred = 0;
			record.TotalBytes = null;
			this.meters[id] = new ProgressMeter(TimeSpan.FromSeconds(5));
			this.progressTimes.Remove(id);
			this.SaveQuietly(record);
		}

		if (raise)
		{
			this.Raise(record);
		}

		return true;
	}

	/// <summary>
	/// Tells the app the state of a transfer: for a platform that changed it under its own lock, where the code of the app
	/// must not run.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	internal void RaiseUpdated(string id)
	{
		TransferRecord? record;
		lock (this.gate)
		{
			if (!this.records.TryGetValue(id, out record))
			{
				return;
			}
		}

		this.Raise(record);
	}

	/// <summary>
	/// A transfer that waited for the network may move again (the network came back): it is queued.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	internal void ClearWaitingForNetwork(string id)
	{
		TransferRecord? record;
		lock (this.gate)
		{
			if (!this.records.TryGetValue(id, out record) || record.State != TransferState.WaitingForNetwork)
			{
				return;
			}

			record.State = TransferState.Queued;
			if (record.FirstStartedAt == record.WaitingSince)
			{
				// Only the wait started the time of the retries: the wait for a place that follows does not consume it
				record.FirstStartedAt = null;
			}

			record.WaitingSince = null;

			this.SaveQuietly(record);
		}

		this.Raise(record);
	}

	/// <summary>
	/// The whole request of the attempt in progress reached the network: kept, so a stop after it does not send again a
	/// request that cannot be repeated.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	internal void MarkRequestSent(string id)
	{
		lock (this.gate)
		{
			if (this.records.TryGetValue(id, out TransferRecord? record) && !record.State.IsFinished() && !record.RequestSent)
			{
				record.RequestSent = true;
				this.SaveQuietly(record);
			}
		}
	}

	/// <summary>
	/// A transfer waits for a network it may use.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	internal void SetWaitingForNetwork(string id)
	{
		TransferRecord? record;
		lock (this.gate)
		{
			if (!this.records.TryGetValue(id, out record) || record.State.IsFinished() || record.State is TransferState.Paused or TransferState.WaitingForNetwork)
			{
				return;
			}

			// The time of the retries runs from the first wait as well
			record.WaitingSince = this.time.GetUtcNow();
			record.FirstStartedAt ??= record.WaitingSince;
			record.State = TransferState.WaitingForNetwork;
			this.SaveQuietly(record);
		}

		this.Raise(record);
	}

	/// <summary>
	/// The bytes moved by an attempt.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="bytes">The bytes moved.</param>
	/// <param name="total">The bytes to move, when known.</param>
	internal void ReportProgress(string id, long bytes, long? total)
	{
		TransferRecord? record;
		bool raise;
		lock (this.gate)
		{
			if (!this.records.TryGetValue(id, out record) || record.State.IsFinished() || record.State == TransferState.Paused)
			{
				return;
			}

			DateTimeOffset now = this.time.GetUtcNow();
			bool started = record.State != TransferState.Running;
			record.State = TransferState.Running;
			if (started)
			{
				record.NextAttemptAt = null;
				record.Error = null;
				record.WaitingSince = null;
			}

			record.FirstStartedAt ??= now;
			record.BytesTransferred = bytes;
			record.TotalBytes = total ?? record.TotalBytes;
			double speed = this.meters.TryGetValue(id, out ProgressMeter? meter) ? meter.Add(now, bytes) : 0;
			(DateTimeOffset lastEvent, DateTimeOffset lastSave, _) = this.progressTimes.TryGetValue(id, out var times) ? times : (DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0);
			raise = started || now - lastEvent >= ProgressEventInterval || bytes == total;
			bool save = started || now - lastSave >= ProgressSaveInterval;
			if (save)
			{
				this.SaveQuietly(record);
			}

			this.progressTimes[id] = (raise ? now : lastEvent, save ? now : lastSave, speed);
		}

		if (raise)
		{
			this.Raise(record);
		}
	}

	/// <summary>
	/// An attempt ended: the transfer ends, or waits for a new attempt.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="outcome">How the attempt ended.</param>
	internal void CompleteAttempt(string id, TransferOutcome outcome)
	{
		TransferRecord? record;
		RetryDecision decision;
		bool renewable = outcome.StatusCode == 401 && this.CanRenew();
		lock (this.gate)
		{
			if (!this.records.TryGetValue(id, out record) || record.State.IsFinished() || record.State == TransferState.Paused)
			{
				// Paused, canceled or forgotten meanwhile: that outcome is not followed
				return;
			}

			DateTimeOffset now = this.time.GetUtcNow();
			TransferRequest request = this.RequestOf(record);
			TransferRetryPolicy policy = request.RetryPolicy ?? this.options.DefaultRetryPolicy;
			if (request.Resumable != null && outcome.Error != null)
			{
				// One of its requests sent is not the whole file: only the last one is
				outcome = outcome with { Error = outcome.Error with { RequestFullySent = record.UploadSent } };
			}

			outcome = ResolveInterruption(record, request, policy, outcome);
			record.FirstStartedAt ??= now;
			decision = RetryDecision.Decide(request, policy, Math.Max(1, record.Attempt), record.FirstStartedAt.Value, outcome, now);
			if (outcome.Interrupted)
			{
				record.Attempt = Math.Max(0, record.Attempt - 1);
			}

			record.StatusCode = outcome.StatusCode ?? record.StatusCode;
			if (outcome.ResponseFile != null)
			{
				record.ResponseFile = this.roots.ToStored(outcome.ResponseFile);
			}

			if (renewable && record.AuthorizationRenewals < MaxAuthorizationRenewals)
			{
				// Not done by the server: the app renews the authorization, then it is sent again, not counted
				decision = new(TransferState.Retrying, null, decision.Error);
				record.NeedsAuthorization = true;
				record.AuthorizationFailures = 0;
				record.Attempt = Math.Max(0, record.Attempt - 1);
			}

			record.State = decision.State;
			record.Error = decision.Error;
			record.NextAttemptAt = decision.NextAttemptAt;
			if (decision.State.IsFinished())
			{
				record.FinishedAt = now;
				this.meters.Remove(id);
				if (decision.State == TransferState.Completed)
				{
					CountAll(record, outcome.ResponseFile);
				}

				TransferStore.TryDelete(this.FilesOf(record).Work);
			}
			else
			{
				// To be sent again: what the attempt ended had sent does not count anymore
				record.RequestSent = false;
			}

			this.SaveQuietly(record);
		}

		this.Raise(record);
		if (decision.State.IsFinished())
		{
			this.StartDelivery(record);
		}
		else
		{
			this.platform.Kick();
		}
	}

	/// <summary>
	/// A transfer completed moved everything: the system may have moved the last bytes while the app was closed (iOS),
	/// and nobody counted them.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <param name="response">The file with the response, when there is one.</param>
	private static void CountAll(TransferRecord record, string? response)
	{
		if (record.Request.Kind == TransferKind.Download && response != null && new FileInfo(response) is { Exists: true } file)
		{
			record.TotalBytes = file.Length;
		}

		record.BytesTransferred = record.TotalBytes ?? record.BytesTransferred;
	}

	/// <summary>
	/// Asks the app to renew the authorization of a transfer refused with 401, in the background: then it is queued
	/// again, or it fails when the app gives up.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	internal void StartRenewal(string id)
	{
		TransferRecord? record;
		lock (this.gate)
		{
			if (!this.records.TryGetValue(id, out record) || !record.NeedsAuthorization || record.State.IsFinished()
				|| record.State == TransferState.Paused || !this.renewing.Add(record))
			{
				return;
			}

			// The time of the retries runs also while the app cannot renew
			record.FirstStartedAt ??= this.time.GetUtcNow();
			record.State = TransferState.Retrying;
			record.NextAttemptAt = null;
			this.SaveQuietly(record);

			// Followed as a delivery: the background time does not end before it
			Task renewal = Task.Run(() => this.RenewAsync(record));
			this.deliveries.Add(renewal);
			_ = renewal.ContinueWith(
				t =>
				{
					lock (this.gate)
					{
						this.deliveries.Remove(t);
					}
				},
				TaskScheduler.Default);
		}

		this.Raise(record);
	}

	/// <summary>
	/// Fails the transfers that wait for the network since the time of their retries: that of the wait, not of the first
	/// attempt (a transfer that moves for hours does not end because the network drops for a moment).
	/// </summary>
	internal void ExpireWaiting()
	{
		List<TransferRecord> expired = [];
		lock (this.gate)
		{
			DateTimeOffset now = this.time.GetUtcNow();
			foreach (TransferRecord record in this.records.Values.Where(r => r.State == TransferState.WaitingForNetwork))
			{
				TransferRetryPolicy policy = record.Request.RetryPolicy?.ToPolicy() ?? this.options.DefaultRetryPolicy;
				if (WaitStartOf(record) is DateTimeOffset first && now - first > policy.MaxRetryDuration)
				{
					record.State = TransferState.Failed;
					record.FinishedAt = now;
					record.Error = new TransferError(TransferErrorKind.Expired, "No network was available within the time of the retries.");
					this.meters.Remove(record.Id);
					TransferStore.TryDelete(this.FilesOf(record).Work);
					this.SaveQuietly(record);
					expired.Add(record);
				}
			}
		}

		foreach (TransferRecord record in expired)
		{
			this.Raise(record);
			this.StartDelivery(record);
		}
	}

	/// <summary>
	/// Gives when something must be checked again: the next attempt after a pause, or the end of the time of a wait for
	/// the network.
	/// </summary>
	/// <returns>The time, or <see langword="null"/> when nothing waits for a time.</returns>
	internal DateTimeOffset? NextWakeUp() => Earliest(this.NextRetryAt(), this.NextExpiry());

	/// <summary>
	/// Tells whether a transfer still has to move bytes, now or later (not ended, not paused).
	/// </summary>
	/// <returns><see langword="true"/> when one has.</returns>
	internal bool HasPendingWork()
	{
		lock (this.gate)
		{
			return this.records.Values.Any(r => !r.State.IsFinished() && r.State != TransferState.Paused);
		}
	}

	/// <summary>
	/// Tells whether a transfer can move bytes now: queued, running, or with its pause after an error ended.
	/// </summary>
	/// <returns><see langword="true"/> when one can.</returns>
	internal bool HasStartableWork()
	{
		DateTimeOffset now = this.time.GetUtcNow();
		lock (this.gate)
		{
			return this.records.Values.Any(r => r.State is TransferState.Queued or TransferState.Running
				|| (r.State == TransferState.Retrying && (r.NextAttemptAt == null || r.NextAttemptAt <= now)));
		}
	}

	/// <summary>
	/// Gives when the next attempt after a pause may start.
	/// </summary>
	/// <returns>The time, or <see langword="null"/> when no transfer waits for a pause.</returns>
	internal DateTimeOffset? NextRetryAt()
	{
		lock (this.gate)
		{
			DateTimeOffset? next = null;
			foreach (TransferRecord record in this.records.Values.Where(r => r.State == TransferState.Retrying))
			{
				next = Earliest(next, record.NextAttemptAt);
			}

			return next;
		}
	}

	/// <summary>
	/// Gives when the time of the first transfer that waits for the network ends (it fails as expired then, with or
	/// without a network).
	/// </summary>
	/// <returns>The time, or <see langword="null"/> when no transfer waits for the network.</returns>
	internal DateTimeOffset? NextExpiry()
	{
		lock (this.gate)
		{
			DateTimeOffset? next = null;
			foreach (TransferRecord record in this.records.Values.Where(r => r.State == TransferState.WaitingForNetwork))
			{
				if (WaitStartOf(record) is DateTimeOffset first)
				{
					TimeSpan duration = (record.Request.RetryPolicy?.ToPolicy() ?? this.options.DefaultRetryPolicy).MaxRetryDuration;
					next = Earliest(next, duration < DateTimeOffset.MaxValue - first ? first + duration : null);
				}
			}

			return next;
		}
	}

	/// <summary>
	/// Gives when the attempt in progress of a transfer started.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <returns>The time, or <see langword="null"/>.</returns>
	internal DateTimeOffset? AttemptStartedAt(string id)
	{
		lock (this.gate)
		{
			return this.records.TryGetValue(id, out TransferRecord? record) ? record.AttemptStartedAt : null;
		}
	}

	/// <summary>
	/// Delivers the outcomes not delivered yet: those whose delivery did not start, and those whose delivery failed once
	/// their pause is over.
	/// </summary>
	internal void DeliverPending()
	{
		List<TransferRecord> pending;
		lock (this.gate)
		{
			DateTimeOffset now = this.time.GetUtcNow();
			pending = [.. this.records.Values
				.Where(r => r.State.IsFinished() && !r.Delivered && !this.delivering.Contains(r)
					&& (!this.deliveryRetryAt.TryGetValue(r, out DateTimeOffset at) || at <= now))
				.OrderBy(r => r.Sequence)];
		}

		foreach (TransferRecord record in pending)
		{
			this.StartDelivery(record);
		}
	}

	/// <summary>
	/// Gives the state of a transfer for a platform.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <returns>The state, or <see langword="null"/> when missing.</returns>
	internal TransferState? StateOf(string id)
	{
		lock (this.gate)
		{
			return this.records.TryGetValue(id, out TransferRecord? record) ? record.State : null;
		}
	}

	/// <summary>
	/// Gives the files of a transfer.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <returns>The files, or <see langword="null"/> when the transfer is missing.</returns>
	internal TransferFiles? FilesFor(string id)
	{
		lock (this.gate)
		{
			return this.records.TryGetValue(id, out TransferRecord? record) ? this.FilesOf(record) : null;
		}
	}

	/// <summary>
	/// Reads the records that could not be read at the start (the device was locked).
	/// </summary>
	internal void LoadMissing()
	{
		lock (this.gate)
		{
			this.LoadRecords();
		}

		this.DeliverPending();
	}

	/// <summary>
	/// The attempts of these transfers are not known by the system anymore, nor their outcome: they start again, unless
	/// their whole request was sent and cannot be repeated.
	/// </summary>
	/// <param name="ids">The ids of the transfers.</param>
	internal void RecoverLost(IEnumerable<string> ids)
	{
		List<TransferRecord> lost = [];
		lock (this.gate)
		{
			foreach (string id in ids)
			{
				if (this.records.TryGetValue(id, out TransferRecord? record) && (record.State == TransferState.Running
					|| (record.RequestSent && !record.State.IsFinished() && record.State != TransferState.Paused)))
				{
					this.RecoverFromProcessDeath(record, this.time.GetUtcNow());
					lost.Add(record);
				}
			}
		}

		foreach (TransferRecord record in lost)
		{
			this.Raise(record);
		}

		this.DeliverPending();
	}

	/// <summary>
	/// Gives the snapshots of the transfers running or waiting (for the notification of Android).
	/// </summary>
	/// <returns>The transfers.</returns>
	internal IReadOnlyList<TransferInfo> GetActiveInfos()
	{
		lock (this.gate)
		{
			return [.. this.records.Values
				.Where(r => r.State is TransferState.Running or TransferState.Queued or TransferState.Retrying or TransferState.WaitingForNetwork)
				.OrderBy(r => r.Sequence)
				.Select(this.ToInfo)];
		}
	}

	/// <summary>
	/// Gives the earliest of two times.
	/// </summary>
	/// <param name="a">A time, or <see langword="null"/>.</param>
	/// <param name="b">A time, or <see langword="null"/>.</param>
	/// <returns>The earliest, or <see langword="null"/> when both are.</returns>
	private static DateTimeOffset? Earliest(DateTimeOffset? a, DateTimeOffset? b) => a == null ? b : b == null ? a : (a < b ? a : b);

	/// <summary>
	/// Tells whether a request whose whole body reached the network may be sent again: it can be repeated, or the policy
	/// says so.
	/// </summary>
	/// <param name="request">The request.</param>
	/// <param name="policy">The retries.</param>
	/// <returns><see langword="true"/> when it may.</returns>
	private static bool MaySendAgain(TransferRequest request, TransferRetryPolicy policy) => request.EffectiveIdempotent || policy.RetryWhenRequestSent;

	/// <summary>
	/// Gives when the wait for the network of a record started.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <returns>The time, or <see langword="null"/>.</returns>
	private static DateTimeOffset? WaitStartOf(TransferRecord record) => record.WaitingSince ?? record.FirstStartedAt;

	/// <summary>
	/// Tells the outcome to who waits for it.
	/// </summary>
	/// <param name="waiting">Who waits, or <see langword="null"/>.</param>
	/// <param name="result">The outcome.</param>
	private static void Complete(List<TaskCompletionSource<TransferResult>>? waiting, TransferResult result)
	{
		foreach (TaskCompletionSource<TransferResult> waiter in waiting ?? [])
		{
			waiter.TrySetResult(result);
		}
	}

	/// <summary>
	/// Turns a stop of the system after the whole request was sent, for a request that cannot be repeated, into a failure
	/// that tells it (the app checks the server); the other stops start again.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <param name="request">The request.</param>
	/// <param name="policy">The retries.</param>
	/// <param name="outcome">How the attempt ended.</param>
	/// <returns>The outcome to decide on.</returns>
	private static TransferOutcome ResolveInterruption(TransferRecord record, TransferRequest request, TransferRetryPolicy policy, TransferOutcome outcome)
	{
		bool sent = record.RequestSent || outcome.Error?.RequestFullySent == true;
		if (!outcome.Interrupted || !sent || MaySendAgain(request, policy))
		{
			return outcome;
		}

		string message = outcome.Error?.Message ?? "The attempt was stopped.";
		return new TransferOutcome(outcome.StatusCode, outcome.ResponseFile, new TransferError(TransferErrorKind.Interrupted, $"{message} The whole request had been sent.", outcome.StatusCode, true));
	}

	/// <summary>
	/// A record found running at start, with an engine whose attempts die with the process: it starts again, not counted
	/// (as a stop of the system), unless its whole request was sent and it cannot be repeated: then it fails, to be
	/// delivered.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <param name="now">Now.</param>
	private void RecoverFromProcessDeath(TransferRecord record, DateTimeOffset now)
	{
		TransferRequest request = this.RequestOf(record);
		TransferRetryPolicy policy = request.RetryPolicy ?? this.options.DefaultRetryPolicy;
		if (record.RequestSent && !MaySendAgain(request, policy))
		{
			record.State = TransferState.Failed;
			record.FinishedAt = now;
			record.NextAttemptAt = null;
			record.Error = new TransferError(TransferErrorKind.Interrupted, "The app was closed while waiting for the answer; the whole request had been sent.", null, true);
		}
		else
		{
			record.State = TransferState.Queued;
			record.Attempt = Math.Max(0, record.Attempt - 1);
		}

		this.SaveQuietly(record);
	}

	/// <summary>
	/// Reads the records on file that are not known yet, under the lock.
	/// </summary>
	private void LoadRecords()
	{
		DateTimeOffset now = this.time.GetUtcNow();
		foreach (TransferRecord record in this.store.LoadAll().Where(r => !this.records.ContainsKey(r.Id)).OrderBy(r => r.Sequence))
		{
			if (record.State == TransferState.Running && this.platform.AttemptsDieWithProcess)
			{
				this.RecoverFromProcessDeath(record, now);
			}

			this.records[record.Id] = record;
			this.sequence = Math.Max(this.sequence, record.Sequence);
		}
	}

	/// <summary>
	/// Gives the request of a record with the paths of the device, under the lock.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <returns>The request.</returns>
	private TransferRequest RequestOf(TransferRecord record) => record.DeviceRequest ??= record.Request.ToRequest(this.roots);

	/// <summary>
	/// Tells whether the app renews the authorizations.
	/// </summary>
	/// <returns><see langword="true"/> when it does, or when its handler could not be created now: the renewal asks it
	/// again.</returns>
	private bool CanRenew()
	{
		try
		{
			return this.handler() is ITransferAuthorizer;
		}
		catch (Exception exception)
		{
			this.logger.LogWarning(exception, "The handler of the transfers could not be created");
			return true;
		}
	}

	/// <summary>
	/// Tells whether a delivery that failed is tried again: a few times, and not for a transfer forgotten meanwhile.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <param name="attempt">The delivery that failed, from 1.</param>
	/// <returns><see langword="true"/> when it is: its time is set.</returns>
	private bool PutOffDelivery(TransferRecord record, int attempt)
	{
		lock (this.gate)
		{
			if (attempt >= MaxDeliveryAttempts || !this.IsCurrent(record))
			{
				return false;
			}

			this.deliveryRetryAt[record] = this.time.GetUtcNow() + this.DeliveryRetryDelay;
			return true;
		}
	}

	/// <summary>
	/// Gives the files of a transfer: those of the library have the hash of the id as their name.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <returns>The files.</returns>
	private TransferFiles FilesOf(TransferRecord record)
	{
		if (record.Files == null)
		{
			string name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(record.Id)));
			record.Files = new(
				this.roots.FromStored(record.Request.ResponseFile) ?? Path.Combine(this.store.ResponsesFolder, name + ".body"),
				Path.Combine(this.store.Folder, "bodies", name + ".body"),
				Path.Combine(this.store.Folder, "resume", name + ".resume"));
		}

		return record.Files;
	}

	/// <summary>
	/// Gives what a platform needs of a record, under the lock.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <returns>The transfer.</returns>
	private PendingTransfer ToPending(TransferRecord record) => new(this.RequestOf(record), record.State, record.NextAttemptAt, this.FilesOf(record))
	{
		NeedsAuthorization = record.NeedsAuthorization,
		Renewing = this.renewing.Contains(record),
		Upload = record.UploadUri == null ? UploadPoint.None : new UploadPoint(new Uri(record.UploadUri), record.UploadSent),
	};

	/// <summary>
	/// Deletes the files next to the response of a transfer: the part of a download, what resumes it, the body of an
	/// error; and the body written by the library.
	/// </summary>
	/// <param name="record">The record.</param>
	private void DeletePartialFiles(TransferRecord record)
	{
		(string response, string work, string resume) = this.FilesOf(record);
		TransferStore.TryDelete(response + ".part");
		TransferStore.TryDelete(response + ".part.validator");
		TransferStore.TryDelete(resume);
		TransferStore.TryDelete(response + TransferStore.ErrorSuffix);
		TransferStore.TryDelete(response + TransferStore.ErrorSuffix + ".part");
		TransferStore.TryDelete(work);
	}

	/// <summary>
	/// Delivers an ended transfer to the app, in the background.
	/// </summary>
	/// <param name="record">The record.</param>
	private void StartDelivery(TransferRecord record)
	{
		lock (this.gate)
		{
			if (record.Delivered || !this.delivering.Add(record))
			{
				return;
			}

			Task delivery = Task.Run(() => this.DeliverAsync(record));
			this.deliveries.Add(delivery);
			_ = delivery.ContinueWith(
				t =>
				{
					lock (this.gate)
					{
						this.deliveries.Remove(t);
						this.delivering.Remove(record);
						if (!this.deliveryRetryAt.ContainsKey(record))
						{
							return;
						}
					}

					// Failed: tried again after its pause, also when nobody calls the manager meanwhile
					_ = Task.Delay(this.DeliveryRetryDelay, this.time).ContinueWith(
						_ =>
						{
							lock (this.gate)
							{
								// The timer tells it is over: the clock may be some instants behind it
								this.deliveryRetryAt.Remove(record);
							}

							this.DeliverPending();
						},
						TaskScheduler.Default);
				},
				TaskScheduler.Default);
		}
	}

	/// <summary>
	/// Delivers an ended transfer: the handler of the app, its notification, the event and the waiters.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <returns>A task that completes when delivered.</returns>
	private async Task DeliverAsync(TransferRecord record)
	{
		TransferResult result;
		int attempt;
		lock (this.gate)
		{
			result = this.ToResult(record);

			// Counted before the handler runs: a process that dies in it counts as a failure of the delivery
			attempt = ++record.DeliveryAttempts;
			if (this.records.TryGetValue(record.Id, out TransferRecord? counted) && ReferenceEquals(counted, record))
			{
				this.SaveQuietly(record);
			}
		}

		TransferNotification? notification = null;
		using var timeout = new CancellationTokenSource(this.HandlerTimeout);
		try
		{
			if (this.handler() is ITransferHandler appHandler)
			{
				// Also a handler that does not look at the token is left at its end
				notification = await appHandler.OnFinishedAsync(result, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
			}
		}
		catch (Exception exception)
		{
			if (this.PutOffDelivery(record, attempt))
			{
				// Tried again later (e.g. the storage of the app was not ready)
				this.logger.LogWarning(exception, "The handler of the transfers failed on {TransferId} (delivery {Attempt}); it is tried again later", record.Id, attempt);
				return;
			}

			// Delivered anyway: a handler that always fails would be called at every start
			this.logger.LogError(exception, "The handler of the transfers failed on {TransferId} (delivery {Attempt}); delivered anyway", record.Id, attempt);
		}

		List<TaskCompletionSource<TransferResult>>? waiting;
		lock (this.gate)
		{
			// Forgotten meanwhile (e.g. by the handler): its record is not written again
			record.Delivered = true;
			this.deliveryRetryAt.Remove(record);
			if (this.records.TryGetValue(record.Id, out TransferRecord? current) && ReferenceEquals(current, record))
			{
				this.SaveQuietly(record);
			}

			this.watchers.Remove(record, out waiting);
		}

		if (notification != null)
		{
			try
			{
				this.notifier.Show(record.Id, notification);
			}
			catch (Exception exception) when (exception is not OutOfMemoryException)
			{
				this.logger.LogWarning(exception, "The notification of {TransferId} could not be shown", record.Id);
			}
		}

		this.Notify(this.TransferFinished, result);
		Complete(waiting, result);
	}

	/// <summary>
	/// Renews the authorization of a transfer with the app, one transfer at a time.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <returns>A task that completes when renewed, given up or put off.</returns>
	private async Task RenewAsync(TransferRecord record)
	{
		IReadOnlyDictionary<string, string>? headers = null;
		bool failed = false;
		await this.renewalTurn.WaitAsync().ConfigureAwait(false);
		try
		{
			TransferUnauthorized? unauthorized = null;
			lock (this.gate)
			{
				if (this.IsCurrent(record) && !record.State.IsFinished())
				{
					string? response = this.roots.FromStored(record.ResponseFile);
					unauthorized = new(this.RequestOf(record), record.AuthorizationRenewals, response != null && File.Exists(response) ? response : null);
				}
			}

			if (unauthorized != null && this.handler() is ITransferAuthorizer authorizer)
			{
				using var timeout = new CancellationTokenSource(this.HandlerTimeout);
				IReadOnlyDictionary<string, string>? renewed = await authorizer.RenewAuthorizationAsync(unauthorized, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
				TransferRequest.ValidateHeaders(renewed ?? new Dictionary<string, string>());
				headers = renewed;
			}
		}
		catch (Exception exception)
		{
			this.logger.LogWarning(exception, "The authorization of {TransferId} could not be renewed", record.Id);
			failed = true;
		}
		finally
		{
			this.renewalTurn.Release();
		}

		lock (this.gate)
		{
			this.renewing.Remove(record);
			if (!this.IsCurrent(record) || record.State.IsFinished())
			{
				// Canceled or forgotten meanwhile
				return;
			}

			this.ApplyRenewal(record, headers, failed);
			this.SaveQuietly(record);
		}

		this.Raise(record);
		if (record.State == TransferState.Failed)
		{
			this.StartDelivery(record);
		}
		else
		{
			this.platform.Kick();
		}
	}

	/// <summary>
	/// Changes a record after the app answered about its authorization, under the lock. A transfer paused meanwhile stays
	/// paused: without new headers the app is asked again when it is resumed.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <param name="headers">The headers given, or <see langword="null"/>.</param>
	/// <param name="failed">Whether the app could not renew it now (it threw).</param>
	private void ApplyRenewal(TransferRecord record, IReadOnlyDictionary<string, string>? headers, bool failed)
	{
		bool paused = record.State == TransferState.Paused;
		if (headers != null)
		{
			// A new dictionary: the one replaced may be read by who has a request of this record
			var merged = record.Request.Headers
				.Where(h => !headers.Keys.Contains(h.Key, StringComparer.OrdinalIgnoreCase))
				.ToDictionary(h => h.Key, h => h.Value);
			foreach ((string name, string value) in headers)
			{
				merged[name] = value;
			}

			record.Request.Headers = merged;
			record.DeviceRequest = null;
			record.NeedsAuthorization = false;
			record.AuthorizationRenewals++;
			record.AuthorizationFailures = 0;

			// The data of iOS to resume a download hold the old headers
			TransferStore.TryDelete(this.FilesOf(record).Resume);
			record.State = paused ? TransferState.Paused : TransferState.Queued;
			return;
		}

		if (paused)
		{
			return;
		}

		DateTimeOffset now = this.time.GetUtcNow();
		if (failed)
		{
			TransferRetryPolicy policy = record.Request.RetryPolicy?.ToPolicy() ?? this.options.DefaultRetryPolicy;
			record.AuthorizationFailures++;
			DateTimeOffset next = now + policy.DelayBefore(record.AuthorizationFailures + 1);
			if (record.AuthorizationFailures < policy.MaxAttempts && next - (record.FirstStartedAt ?? now) <= policy.MaxRetryDuration)
			{
				record.State = TransferState.Retrying;
				record.NextAttemptAt = next;
				return;
			}
		}

		record.NeedsAuthorization = false;
		record.State = TransferState.Failed;
		record.FinishedAt = now;
		this.meters.Remove(record.Id);
		TransferStore.TryDelete(this.FilesOf(record).Work);
	}

	/// <summary>
	/// Tells whether a record is still the one of its transfer (not forgotten), under the lock.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <returns><see langword="true"/> when it is.</returns>
	private bool IsCurrent(TransferRecord record) => this.records.TryGetValue(record.Id, out TransferRecord? current) && ReferenceEquals(current, record);

	/// <summary>
	/// Raises an event: a handler of the app that throws is logged, it does not break the transfer nor the other handlers.
	/// </summary>
	/// <typeparam name="T">What the event tells.</typeparam>
	/// <param name="handlers">The handlers, or <see langword="null"/>.</param>
	/// <param name="value">What to tell.</param>
	private void Notify<T>(EventHandler<T>? handlers, T value)
	{
		foreach (Delegate single in handlers?.GetInvocationList() ?? [])
		{
			try
			{
				((EventHandler<T>)single).Invoke(this, value);
			}
			catch (Exception exception)
			{
				this.logger.LogError(exception, "A handler of the events of the transfers failed");
			}
		}
	}

	/// <summary>
	/// Raises the event of a change.
	/// </summary>
	/// <param name="record">The record.</param>
	private void Raise(TransferRecord record)
	{
		TransferInfo info;
		lock (this.gate)
		{
			info = this.ToInfo(record);
		}

		this.Notify(this.TransferUpdated, info);
	}

	/// <summary>
	/// Writes a record; a failure is logged (the state in memory goes on).
	/// </summary>
	/// <param name="record">The record.</param>
	private void SaveQuietly(TransferRecord record)
	{
		try
		{
			this.store.Save(record);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			this.logger.LogWarning(exception, "The record of {TransferId} could not be written", record.Id);
		}
	}

	/// <summary>
	/// Gives the snapshot of a record, under the lock.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <returns>The snapshot.</returns>
	private TransferInfo ToInfo(TransferRecord record)
	{
		double speed = record.State == TransferState.Running && this.progressTimes.TryGetValue(record.Id, out var times) ? times.Speed : 0;
		return new(
			this.RequestOf(record),
			record.State,
			new TransferProgress(record.BytesTransferred, record.TotalBytes, speed),
			record.Attempt,
			record.CreatedAt,
			record.NextAttemptAt,
			record.Error)
		{
			Delivered = record.Delivered,
		};
	}

	/// <summary>
	/// Gives the result of an ended record, under the lock.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <returns>The result.</returns>
	private TransferResult ToResult(TransferRecord record)
	{
		string? response = this.roots.FromStored(record.ResponseFile);
		return new(
			this.RequestOf(record),
			record.State,
			record.StatusCode,
			response != null && File.Exists(response) ? response : null,
			record.Error,
			record.Attempt,
			record.FinishedAt ?? this.time.GetUtcNow())
		{
			UploadUri = record.UploadUri == null ? null : new Uri(record.UploadUri),
		};
	}
}
