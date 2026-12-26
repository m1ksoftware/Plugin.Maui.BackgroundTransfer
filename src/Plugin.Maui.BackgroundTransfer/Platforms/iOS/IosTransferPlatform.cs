// --------------------------------------------------------------------------------------------------------------------
// File:        IosTransferPlatform.cs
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

using Foundation;
using Microsoft.Extensions.Logging;
using Plugin.Maui.BackgroundTransfer.Core;
using UIKit;

namespace Plugin.Maui.BackgroundTransfer.Platforms.iOS;

/// <summary>
/// The transfers on iOS and Mac Catalyst: one background <see cref="NSUrlSession"/> of the app, whose tasks the system moves also while
/// the app is suspended or closed, and delivers when it starts the app again in the background.
/// </summary>
/// <remarks>
/// <para>
/// The system queues the tasks itself: at most <see cref="BackgroundTransferOptions.MaxConcurrentTransfers"/> connections
/// per server (with HTTP/2 several tasks may share one connection, so more may move at the same time). The time of the
/// retries starts with the first bytes moved, not when the task waits in the queue of the system.
/// </para>
/// <para>
/// A background session waits for the network by itself and never tells it: while the app runs, the state of the network
/// is followed to show <see cref="TransferState.WaitingForNetwork"/> (and the transfers expire after the time of the
/// retries); in the background a task without network ends when <see cref="BackgroundTransferOptions.IosResourceTimeout"/>
/// passes, as <see cref="TransferErrorKind.Expired"/>.
/// </para>
/// <para>
/// A transfer is prepared (its body written on a file, when it is not just the file of the app) out of the lock, then
/// handed to the system. A resumable upload is a task for each request of its protocol, all in the background session:
/// the answer of one prepares the next, also when the system starts the app only for that.
/// </para>
/// </remarks>
internal sealed class IosTransferPlatform : ITransferPlatform
{
	/// <summary>
	/// The key of the data to resume a download in the errors of the session.
	/// </summary>
	private const string ResumeDataKey = "NSURLSessionDownloadTaskResumeData";

	/// <summary>
	/// The key of the reason of a cancel by the system in the errors of the session.
	/// </summary>
	private const string CancelReasonKey = "NSURLErrorBackgroundTaskCancelledReasonKey";

	/// <summary>
	/// The bytes of the copies of bodies written before their turn: more would fill the device with a long queue. The
	/// transfers left get theirs when one before them ends, so the app has to run then.
	/// </summary>
	private const long MaxPreparedBytes = 512L * 1024 * 1024;

	/// <summary>
	/// The margin under the time of a task (resource timeout) for which a timeout is taken as its end.
	/// </summary>
	private static readonly TimeSpan ResourceTimeoutMargin = TimeSpan.FromMinutes(1);

	/// <summary>
	/// The lock of the tasks.
	/// </summary>
	private readonly object gate = new();

	/// <summary>
	/// The tasks alive, by id of transfer.
	/// </summary>
	private readonly Dictionary<string, NSUrlSessionTask> tasks = new(StringComparer.Ordinal);

	/// <summary>
	/// The transfers without a task that must not get another one now, by id: those being prepared, and those whose task
	/// ended and is being handled. Canceled when the transfer is stopped.
	/// </summary>
	private readonly Dictionary<string, CancellationTokenSource> held = new(StringComparer.Ordinal);

	/// <summary>
	/// The resumable uploads in progress, by id.
	/// </summary>
	private readonly Dictionary<string, ResumableSession> uploads = new(StringComparer.Ordinal);

	/// <summary>
	/// The bodies being written.
	/// </summary>
	private readonly HashSet<Task> preparations = [];

	/// <summary>
	/// Writes one body at a time.
	/// </summary>
	private readonly SemaphoreSlim writeTurn = new(1, 1);

	/// <summary>
	/// The files of the downloads moved by the session, by id, until the task completes.
	/// </summary>
	private readonly Dictionary<string, string> downloaded = new(StringComparer.Ordinal);

	/// <summary>
	/// The options.
	/// </summary>
	private readonly BackgroundTransferOptions options;

	/// <summary>
	/// The log.
	/// </summary>
	private readonly ILogger logger;

	/// <summary>
	/// The network, followed while the app runs.
	/// </summary>
	private readonly INetworkStatus network;

	/// <summary>
	/// Asks again the authorizations the app could not renew, after their pause (while the app runs; otherwise at its
	/// next start).
	/// </summary>
	private readonly Timer renewalTimer;

	/// <summary>
	/// The coordinator, once started.
	/// </summary>
	private TransferCoordinator? coordinator;

	/// <summary>
	/// The session, once started.
	/// </summary>
	private NSUrlSession? session;

	/// <summary>
	/// The handler of the system for the end of the events of the session, when given.
	/// </summary>
	private Action? backgroundEventsCompletion;

	/// <summary>
	/// Whether the events of the session ended before their handler was given.
	/// </summary>
	private bool backgroundEventsFinished;

	/// <summary>
	/// Whether the tasks left by a previous run were read.
	/// </summary>
	private bool reconciled;

	/// <summary>
	/// Whether some transfers wait for the space of the copies before them.
	/// </summary>
	private volatile bool copiesPutOff;

	/// <summary>
	/// Whether the session was opened.
	/// </summary>
	private int opened;

	/// <summary>
	/// The observers of the device unlocked, while the session waits for it.
	/// </summary>
	private NSObject[] unlockObservers = [];

	/// <summary>
	/// Initializes a new instance of the <see cref="IosTransferPlatform"/> class.
	/// </summary>
	/// <param name="options">The options.</param>
	/// <param name="logger">The log.</param>
	public IosTransferPlatform(BackgroundTransferOptions options, ILogger logger)
	{
		this.options = options;
		this.logger = logger;
		this.network = new MauiNetworkStatus();
		this.network.Changed += (_, _) => this.Kick();
		this.renewalTimer = new Timer(_ => this.Kick());
	}

	/// <summary>
	/// Gets the identifier of the background session of the app.
	/// </summary>
	public static string SessionIdentifier => (NSBundle.MainBundle.BundleIdentifier ?? "app") + ".backgroundtransfer";

	/// <summary>
	/// Gets a value indicating whether the attempts die with the process: no, the system goes on with them.
	/// </summary>
	public bool AttemptsDieWithProcess => false;

	/// <summary>
	/// Sets the handler given by the system with the events of the session, called when they were handled (at once when
	/// they ended before it was given: the session starts with the app, just before).
	/// </summary>
	internal Action BackgroundEventsCompletion
	{
		set
		{
			lock (this.gate)
			{
				this.backgroundEventsCompletion = value;

				// Without a session (the device is locked) nothing is delivered now: the system keeps the events
				if (!this.backgroundEventsFinished && this.session != null)
				{
					return;
				}
			}

			this.OnBackgroundEventsFinished();
		}
	}

	/// <summary>
	/// Gets the coordinator.
	/// </summary>
	internal TransferCoordinator? Coordinator => this.coordinator;

	/// <summary>
	/// Starts the session. When the records cannot be read yet (the system started the app with the device still locked)
	/// it is opened later: the outcomes of transfers not known would be lost.
	/// </summary>
	/// <param name="coordinator">The coordinator.</param>
	public void Start(TransferCoordinator coordinator)
	{
		this.coordinator = coordinator;
		if (!coordinator.HasUnreadRecords)
		{
			this.OpenSession(coordinator);
			return;
		}

		this.logger.LogInformation("The transfers cannot be read yet: they start when the device is unlocked");
		void Open(object? sender, NSNotificationEventArgs e) => Task.Run(() =>
		{
			coordinator.LoadMissing();
			this.OpenSession(coordinator);
		});

		// An app on screen has the device unlocked: what cannot be read then is damaged, and does not stop the others
		this.unlockObservers = [UIApplication.Notifications.ObserveProtectedDataDidBecomeAvailable(Open), UIApplication.Notifications.ObserveDidBecomeActive(Open)];
	}

	/// <summary>
	/// Opens the session, once (the system gives back its tasks and their outcomes), and reads the tasks left.
	/// </summary>
	/// <param name="coordinator">The coordinator.</param>
	private void OpenSession(TransferCoordinator coordinator)
	{
		if (Interlocked.Exchange(ref this.opened, 1) != 0)
		{
			return;
		}

		foreach (NSObject observer in this.unlockObservers)
		{
			observer.Dispose();
		}

		NSUrlSessionConfiguration configuration = NSUrlSessionConfiguration.CreateBackgroundSessionConfiguration(SessionIdentifier);
		configuration.Discretionary = false;
		configuration.WaitsForConnectivity = true;
		configuration.AllowsCellularAccess = true;
		configuration.HttpMaximumConnectionsPerHost = Math.Max(1, this.options.MaxConcurrentTransfers);
		configuration.TimeoutIntervalForRequest = Math.Max(this.options.IdleTimeout.TotalSeconds, this.options.ResponseTimeout.TotalSeconds);
		configuration.TimeoutIntervalForResource = this.options.IosResourceTimeout.TotalSeconds;

		// The transfers are independent, as on Android: the cookies of the app (perhaps of the user before) do not go with
		// them, and theirs do not go in the app
		configuration.HttpCookieStorage = null;
		configuration.HttpShouldSetCookies = false;
		configuration.HttpCookieAcceptPolicy = NSHttpCookieAcceptPolicy.Never;
		this.options.Ios.ConfigureSession?.Invoke(configuration);
		configuration.SessionSendsLaunchEvents = true;
		var queue = new NSOperationQueue { MaxConcurrentOperationCount = 1, Name = SessionIdentifier };
		this.session = NSUrlSession.FromConfiguration(configuration, new TransferSessionDelegate(this), queue);
		this.session.GetAllTasks(existing =>
		{
			List<string> lost;
			lock (this.gate)
			{
				foreach (NSUrlSessionTask task in existing)
				{
					string? id = task.TaskDescription;
					TransferState? state = id == null ? null : coordinator.StateOf(id);
					if (id == null || state == null || state.Value.IsFinished() || state == TransferState.Paused)
					{
						task.Cancel();
						continue;
					}

					this.tasks[id] = task;
				}

				// The system knows also the tasks ended meanwhile: a transfer started without one lost its outcome
				lost = [.. coordinator.GetPending().Select(t => t.Id).Where(id => !this.IsTaken(id))];
				this.reconciled = true;
			}

			coordinator.RecoverLost(lost);
			this.Kick();
		});
	}

	/// <summary>
	/// Starts the transfers that have no task (new, resumed, retried after their pause) and cancels the tasks
	/// of the transfers ended meanwhile.
	/// </summary>
	/// <param name="atStart">Not used: the tasks left are found in the session.</param>
	public void Kick(bool atStart = false)
	{
		TransferCoordinator? owner = this.coordinator;
		if (owner == null || this.session == null)
		{
			return;
		}

		lock (this.gate)
		{
			if (!this.reconciled)
			{
				return;
			}
		}

		// The network first: a transfer whose network came back (perhaps already moved by the system) does not expire
		this.RefreshNetworkStates();
		owner.ExpireWaiting();

		// What runs code of the app is done after the lock
		List<(PendingTransfer Transfer, CancellationTokenSource Hold)> starting = [];
		List<string> renewals = [];
		List<string> waiting = [];
		lock (this.gate)
		{
			foreach ((string id, NSUrlSessionTask task) in this.tasks.ToArray())
			{
				TransferState? state = owner.StateOf(id);
				if (state == null || state.Value.IsFinished() || state == TransferState.Paused)
				{
					task.Cancel();
					this.tasks.Remove(id);
				}
			}

			DateTimeOffset? renewAt = null;
			IReadOnlyList<PendingTransfer> pending = owner.GetPending();
			PendingTransfer[] copied = [.. pending.Where(t => CopySizeOf(t) != null && this.IsTaken(t.Id))];
			int copies = copied.Length;
			long copiedBytes = copied.Sum(t => CopySizeOf(t)!());
			this.copiesPutOff = false;
			foreach (PendingTransfer transfer in pending)
			{
				if (this.IsTaken(transfer.Id) || transfer.Renewing)
				{
					continue;
				}

				if (!transfer.NeedsAuthorization)
				{
					if (CopySizeOf(transfer) is Func<long> size)
					{
						if (copies >= Math.Max(1, this.options.MaxConcurrentTransfers) && (copiedBytes >= MaxPreparedBytes || copiedBytes + size() > MaxPreparedBytes))
						{
							// Full: from here on the sizes are not read
							copiedBytes = MaxPreparedBytes;
							this.copiesPutOff = true;
							continue;
						}

						copies++;
						copiedBytes += size();
					}

					starting.Add((transfer, this.Hold(transfer.Id)));
				}
				else if (transfer.NextAttemptAt is DateTimeOffset at && at > DateTimeOffset.UtcNow)
				{
					renewAt = renewAt == null || at < renewAt ? at : renewAt;
				}
				else if (this.network.IsAvailable(true))
				{
					renewals.Add(transfer.Id);
				}
				else
				{
					// Asked when the network comes back (Changed)
					waiting.Add(transfer.Id);
				}
			}

			if (renewAt is DateTimeOffset next)
			{
				TimeSpan wait = next - DateTimeOffset.UtcNow;
				this.renewalTimer.Change(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
			}
		}

		starting.ForEach(item => this.Prepare(owner, item.Transfer, item.Hold, null));
		renewals.ForEach(owner.StartRenewal);
		waiting.ForEach(owner.SetWaitingForNetwork);
		this.RefreshNetworkStates();
	}

	/// <summary>
	/// Stops the task of a transfer: a download paused keeps the data to go on from where it was.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="keepPartial">Whether a download keeps what it received.</param>
	/// <returns>A task that completes when asked to stop.</returns>
	public Task StopAttemptAsync(string id, bool keepPartial)
	{
		NSUrlSessionTask? task;
		lock (this.gate)
		{
			if (this.held.Remove(id, out CancellationTokenSource? hold))
			{
				hold.Cancel();
			}

			this.uploads.Remove(id);
			this.tasks.Remove(id, out task);
		}

		if (this.copiesPutOff)
		{
			// Its copy goes: the next one may be written
			_ = Task.Run(() => this.Kick());
		}

		if (task == null)
		{
			return Task.CompletedTask;
		}

		if (keepPartial && task is NSUrlSessionDownloadTask download && this.coordinator?.FilesFor(id) is TransferFiles files)
		{
			var done = new TaskCompletionSource();
			download.Cancel(data =>
			{
				SaveResumeData(files.Resume, data);
				done.TrySetResult();
			});
			return done.Task;
		}

		task.Cancel();
		return Task.CompletedTask;
	}

	/// <summary>
	/// The bytes sent by an upload.
	/// </summary>
	/// <param name="task">The task.</param>
	/// <param name="sent">The bytes sent.</param>
	/// <param name="expected">The bytes to send.</param>
	internal void OnSent(NSUrlSessionTask task, long sent, long expected)
	{
		if (task.TaskDescription is string id && !this.IsStale(id, task))
		{
			long before = 0;
			long? total = expected > 0 ? expected : null;
			if (this.UploadOf(id, task) is ResumableSession upload)
			{
				before = upload.Offset;
				total = upload.Length;
				if (expected > 0 && sent >= expected)
				{
					upload.MarkSent();
				}
			}

			this.coordinator?.ReportProgress(id, before + sent, total);
			if (expected > 0 && before + sent >= total)
			{
				this.coordinator?.MarkRequestSent(id);
			}
		}
	}

	/// <summary>
	/// The body of the request of a download is being sent: once it is whole, a request that cannot be repeated is not
	/// sent again.
	/// </summary>
	/// <param name="task">The task.</param>
	/// <param name="sent">The bytes sent.</param>
	/// <param name="expected">The bytes to send.</param>
	internal void OnRequestSent(NSUrlSessionTask task, long sent, long expected)
	{
		if (expected > 0 && sent >= expected && task.TaskDescription is string id && !this.IsStale(id, task) && this.coordinator?.IsResumableUpload(id) == false)
		{
			this.coordinator.MarkRequestSent(id);
		}
	}

	/// <summary>
	/// The bytes received by a download.
	/// </summary>
	/// <param name="task">The task.</param>
	/// <param name="written">The bytes received.</param>
	/// <param name="expected">The bytes to receive, or a negative value.</param>
	internal void OnReceived(NSUrlSessionTask task, long written, long expected)
	{
		if (task.TaskDescription is string id && this.coordinator?.IsResumableUpload(id) == false)
		{
			this.coordinator.ReportProgress(id, written, expected > 0 ? expected : null);
		}
	}

	/// <summary>
	/// A part of the response of an upload: appended to its partial file.
	/// </summary>
	/// <param name="task">The task.</param>
	/// <param name="data">The bytes.</param>
	internal void OnData(NSUrlSessionTask task, NSData data)
	{
		// A response without a body comes as empty data, which has no stream (AsStream throws): OnCompleted writes its file
		if (data.Length == 0 || task.TaskDescription is not string id || this.coordinator?.FilesFor(id)?.Response is not string response)
		{
			return;
		}

		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(response)!);
			using var file = new FileStream(response + ".part", FileMode.Append, FileAccess.Write, FileShare.None);
			using Stream bytes = data.AsStream();
			bytes.CopyTo(file);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			this.logger.LogWarning(exception, "The response of {TransferId} could not be written", id);
		}
	}

	/// <summary>
	/// A download ended: its file is moved now (the system deletes it when the callback returns).
	/// </summary>
	/// <param name="task">The task.</param>
	/// <param name="location">The file of the system.</param>
	internal void OnDownloaded(NSUrlSessionTask task, NSUrl location)
	{
		if (task.TaskDescription is not string id || this.IsStale(id, task) || this.coordinator?.FilesFor(id) is not TransferFiles files || location.Path is not string path)
		{
			return;
		}

		if (this.coordinator.StateOf(id) is not TransferState state || state.IsFinished() || state == TransferState.Paused)
		{
			// Canceled or paused while it ended: the file of the app is not touched
			return;
		}

		string response = files.Response;

		bool error = task.Response is NSHttpUrlResponse { StatusCode: < 200 or >= 300 };
		if (this.coordinator.IsResumableUpload(id))
		{
			// A request of the protocol: only the body of an error tells something
			if (!error)
			{
				return;
			}
		}
		else if (error)
		{
			// The error of a download does not take the place of the file of the app (e.g. a good copy it had)
			response += TransferStore.ErrorSuffix;
		}

		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(response)!);
			File.Move(path, response, true);
			TransferStore.TryDelete(files.Resume);
			lock (this.gate)
			{
				this.downloaded[id] = response;
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			this.logger.LogWarning(exception, "The download of {TransferId} could not be moved", id);
		}
	}

	/// <summary>
	/// A task waits for a network.
	/// </summary>
	/// <param name="task">The task.</param>
	internal void OnWaitingForConnectivity(NSUrlSessionTask task)
	{
		if (task.TaskDescription is string id)
		{
			this.coordinator?.SetWaitingForNetwork(id);
		}
	}

	/// <summary>
	/// A task ended: its outcome goes to the coordinator.
	/// </summary>
	/// <param name="task">The task.</param>
	/// <param name="error">The error, or <see langword="null"/>.</param>
	internal void OnCompleted(NSUrlSessionTask task, NSError? error)
	{
		if (task.TaskDescription is not string id || this.coordinator is not TransferCoordinator owner)
		{
			return;
		}

		string? moved;
		CancellationTokenSource hold;
		lock (this.gate)
		{
			bool known = this.tasks.TryGetValue(id, out NSUrlSessionTask? current);
			if (known && current!.TaskIdentifier != task.TaskIdentifier)
			{
				// An old task of the transfer (stopped, then a new one created): its outcome is not the one of the attempt
				return;
			}

			if (!known && (this.held.ContainsKey(id) || (error is { Code: -999 } && error.UserInfo?[CancelReasonKey] == null)))
			{
				// Canceled by the library (pause, cancel, transfer ended, perhaps resumed already): nothing to report
				return;
			}

			// Until its outcome is known nobody starts it again
			this.tasks.Remove(id);
			this.downloaded.Remove(id, out moved);
			hold = this.Hold(id);
		}

		TransferOutcome? outcome = null;
		if (this.UploadOf(id, task) is ResumableSession upload && error == null)
		{
			TransferError? refused = upload.Answer(
				task.Response is NSHttpUrlResponse answer ? (int)answer.StatusCode : 0,
				name => (task.Response as NSHttpUrlResponse)?.GetHttpHeaderValue(name));
			if (refused == null && upload.Step != ResumableStep.Done)
			{
				if (owner.FindPending(id) is PendingTransfer transfer)
				{
					this.Prepare(owner, transfer, hold, upload);
				}
				else
				{
					this.Release(id, hold);
				}

				return;
			}

			if (refused != null)
			{
				outcome = this.OutcomeOf(owner, id, task, null, moved) with { Error = refused };
			}
		}
		else if (error == null && owner.IsResumableUpload(id))
		{
			// The answer of a request of the protocol, not of the upload
			outcome = new(null, null, new TransferError(TransferErrorKind.LocalFile, "The file of the body is missing."));
		}

		lock (this.gate)
		{
			this.uploads.Remove(id);
		}

		owner.CompleteAttempt(id, outcome ?? this.OutcomeOf(owner, id, task, error, moved));
		this.Release(id, hold);
		if (this.copiesPutOff || owner.FindPending(id) != null)
		{
			// To be tried again (the signal of the coordinator came while it was held), or the next copy can be written
			this.Kick();
		}
	}

	/// <summary>
	/// The system delivered every event of the session (the app was started in the background for them): its handler is
	/// called after the outcomes were delivered to the app.
	/// </summary>
	internal void OnBackgroundEventsFinished()
	{
		Action? completion;
		lock (this.gate)
		{
			completion = this.backgroundEventsCompletion;
			this.backgroundEventsCompletion = null;
			this.backgroundEventsFinished = completion == null;
		}

		if (completion == null)
		{
			return;
		}

		Task[] writing;
		lock (this.gate)
		{
			writing = [.. this.preparations];
		}

		// Also the next part of a resumable upload is handed to the system before the app sleeps again
		var limit = TimeSpan.FromSeconds(20);
		Task delivered = this.coordinator?.WaitForDeliveriesAsync(limit) ?? Task.CompletedTask;
		_ = Task.WhenAny(Task.WhenAll([delivered, .. writing]), Task.Delay(limit)).ContinueWith(_ => MainThread.BeginInvokeOnMainThread(completion), TaskScheduler.Default);
	}

	/// <summary>
	/// Saves the data to resume a download.
	/// </summary>
	/// <param name="file">Their file.</param>
	/// <param name="data">The data, or <see langword="null"/>.</param>
	private static void SaveResumeData(string file, NSData? data)
	{
		if (data == null || data.Length == 0)
		{
			return;
		}

		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(file)!);
			data.Save(NSUrl.FromFilename(file), true, out _);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			// The download starts again from the beginning
		}
	}

	/// <summary>
	/// Gives what reads the bytes of the copy a transfer needs before it is handed to the system: a form, or an upload that
	/// goes on (the copy has the bytes left, at most these).
	/// </summary>
	/// <param name="transfer">The transfer.</param>
	/// <returns>What reads them, or <see langword="null"/> when its file is sent as it is.</returns>
	private static Func<long>? CopySizeOf(PendingTransfer transfer)
	{
		TransferRequest request = transfer.Request;
		if (request.Multipart == null && (request.Resumable == null || (transfer.Upload.Uri == null && request.Resumable.ChunkSize == null)))
		{
			return null;
		}

		return () =>
		{
			var file = new FileInfo(request.BodyFilePath!);
			return file.Exists ? Math.Min(file.Length, request.Resumable?.ChunkSize ?? long.MaxValue) : 0;
		};
	}

	/// <summary>
	/// Tells an error of the session by kind.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="error">The error.</param>
	/// <param name="status">The status, when the server answered.</param>
	/// <param name="sent">Whether the whole request was sent.</param>
	/// <returns>The outcome.</returns>
	private TransferOutcome OutcomeOfError(string id, NSError error, int? status, bool sent)
	{
		long code = (long)error.Code;
		if (code == -999 && error.UserInfo?[CancelReasonKey] != null)
		{
			// Canceled by the system (the app closed by the user, background disabled, resources): it starts again later,
			// unless its whole request was sent and it cannot be repeated (the coordinator decides)
			return TransferOutcome.InterruptedBySystem(error.LocalizedDescription, sent);
		}

		if (code == -1001 && this.coordinator?.AttemptStartedAt(id) is DateTimeOffset started
			&& DateTimeOffset.UtcNow - started >= this.options.IosResourceTimeout - ResourceTimeoutMargin)
		{
			// The time of the task ran out (e.g. no network for all of it): not a slow server
			return new(status, null, new TransferError(TransferErrorKind.Expired, $"{error.Domain} {code}: the time of the transfer ran out.", status, sent));
		}

		TransferErrorKind kind = code switch
		{
			-1009 or -1018 or -1020 => TransferErrorKind.NoNetwork,
			-1005 or -1017 or -1011 => TransferErrorKind.ConnectionLost,
			-1003 or -1004 or -1006 => TransferErrorKind.HostUnreachable,
			-1001 => sent ? TransferErrorKind.ResponseTimeout : TransferErrorKind.IdleTimeout,
			-1200 or -1201 or -1202 or -1203 or -1204 or -1205 or -1206 or -2000 => TransferErrorKind.SecureConnectionFailed,
			-1100 or -1102 or -3000 or -3001 or -3002 or -3003 or -3004 or -3005 => TransferErrorKind.LocalFile,
			-997 or -999 => TransferErrorKind.Interrupted,
			_ => TransferErrorKind.Unknown,
		};
		this.logger.LogInformation("Transfer error {Domain} {Code}: {Description}", error.Domain, code, error.LocalizedDescription);
		return new(status, null, new TransferError(kind, $"{error.Domain} {code}: {error.LocalizedDescription}", status, sent));
	}

	/// <summary>
	/// Gives the outcome of a task that ended.
	/// </summary>
	/// <param name="owner">The coordinator.</param>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="task">The task.</param>
	/// <param name="error">Its error, or <see langword="null"/>.</param>
	/// <param name="moved">The file already moved to its place, or <see langword="null"/>.</param>
	/// <returns>The outcome.</returns>
	private TransferOutcome OutcomeOf(TransferCoordinator owner, string id, NSUrlSessionTask task, NSError? error, string? moved)
	{
		TransferFiles? files = owner.FilesFor(id);
		string? response = files?.Response;
		int? status = task.Response is NSHttpUrlResponse http ? (int)http.StatusCode : null;
		bool download = task is NSUrlSessionDownloadTask && !owner.IsResumableUpload(id);
		if (error != null)
		{
			bool sent = task.BytesExpectedToSend > 0 ? task.BytesSent >= task.BytesExpectedToSend : status != null;
			if (download && files != null && error.UserInfo?[ResumeDataKey] is NSData resume)
			{
				SaveResumeData(files.Resume, resume);
			}

			TransferStore.TryDelete(response + ".part");
			return this.OutcomeOfError(id, error, status, sent);
		}

		string? file = moved;
		if (file == null && download && status is >= 200 and < 300)
		{
			// Received but not written on its file (no space, no permission): not a success without its file
			return new(status, null, new TransferError(TransferErrorKind.LocalFile, "The file downloaded could not be moved to its place.", status, true));
		}

		if (file == null && response != null && !download)
		{
			// The response of an upload: its parts written, or empty
			try
			{
				string part = response + ".part";
				Directory.CreateDirectory(Path.GetDirectoryName(response)!);
				if (!File.Exists(part))
				{
					File.WriteAllBytes(part, []);
				}

				File.Move(part, response, true);
				file = response;
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
			{
				return new(status, null, new TransferError(TransferErrorKind.LocalFile, exception.Message, status, true));
			}
		}

		return status is >= 200 and < 300
			? new(status, file, null)
			: new(status, file, new TransferError(TransferErrorKind.HttpStatus, $"The server answered {status}.", status, true));
	}

	/// <summary>
	/// Tells whether a transfer has a task, or is held, under the lock.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <returns><see langword="true"/> when it has.</returns>
	private bool IsTaken(string id) => this.tasks.ContainsKey(id) || this.held.ContainsKey(id);

	/// <summary>
	/// Holds a transfer: it gets no other task until released, under the lock.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <returns>What is canceled when the transfer is stopped.</returns>
	private CancellationTokenSource Hold(string id)
	{
		var hold = new CancellationTokenSource();
		this.held[id] = hold;
		return hold;
	}

	/// <summary>
	/// Releases a transfer held, unless it was stopped meanwhile (and perhaps held again).
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="hold">What <see cref="Hold"/> gave.</param>
	/// <returns><see langword="true"/> when it was still held.</returns>
	private bool Release(string id, CancellationTokenSource hold)
	{
		lock (this.gate)
		{
			return this.held.TryGetValue(id, out CancellationTokenSource? current) && ReferenceEquals(current, hold) && this.held.Remove(id);
		}
	}

	/// <summary>
	/// Gives the resumable upload of a task: the one in progress, or the one read from the task when the system started the
	/// app again with it.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="task">The task.</param>
	/// <returns>The upload, or <see langword="null"/> when the transfer is not one (or its file is missing).</returns>
	private ResumableSession? UploadOf(string id, NSUrlSessionTask task)
	{
		if (this.coordinator is not TransferCoordinator owner || !owner.IsResumableUpload(id))
		{
			return null;
		}

		lock (this.gate)
		{
			if (this.uploads.TryGetValue(id, out ResumableSession? known))
			{
				return known;
			}
		}

		if (owner.FindPending(id) is not PendingTransfer transfer)
		{
			return null;
		}

		try
		{
			ResumableSession upload = NewUpload(owner, transfer);
			upload.GoTo(task.OriginalRequest?.HttpMethod, task.OriginalRequest?.Headers?[ResumableSession.OffsetHeader]?.ToString());
			lock (this.gate)
			{
				this.uploads[id] = upload;
			}

			return upload;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	/// <summary>
	/// Starts following a resumable upload.
	/// </summary>
	/// <param name="owner">The coordinator.</param>
	/// <param name="transfer">The transfer.</param>
	/// <returns>The upload.</returns>
	/// <exception cref="IOException">The file is missing or cannot be read.</exception>
	private static ResumableSession NewUpload(TransferCoordinator owner, PendingTransfer transfer)
		=> new(transfer.Request, transfer.Upload, point => owner.SetUpload(transfer.Id, point));

	/// <summary>
	/// Prepares a transfer held and hands it to the system: at once when its body is the file of the app, otherwise after
	/// the body is written on a file (a background session sends only files).
	/// </summary>
	/// <param name="owner">The coordinator.</param>
	/// <param name="transfer">The transfer.</param>
	/// <param name="hold">What <see cref="Hold"/> gave.</param>
	/// <param name="upload">The resumable upload that goes on in the same attempt, or <see langword="null"/> for a new
	/// attempt.</param>
	private void Prepare(TransferCoordinator owner, PendingTransfer transfer, CancellationTokenSource hold, ResumableSession? upload)
	{
		bool newAttempt = upload == null;
		try
		{
			if (transfer.Request.Resumable != null && upload == null)
			{
				upload = NewUpload(owner, transfer);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			this.Fail(owner, transfer.Id, hold, newAttempt, new TransferError(TransferErrorKind.LocalFile, exception.Message));
			return;
		}

		bool whole = upload == null ? transfer.Request.Multipart == null : upload.Step != ResumableStep.Send || (upload.Offset == 0 && upload.IsLast);
		if (whole)
		{
			this.StartTask(owner, transfer, hold, newAttempt, upload, transfer.Request.BodyFilePath, upload?.Step == ResumableStep.Send ? ResumableSession.PartContentType : transfer.Request.ContentType);
			return;
		}

		Task writing = Task.Run(() => this.WriteAndStartAsync(owner, transfer, hold, newAttempt, upload));
		lock (this.gate)
		{
			this.preparations.Add(writing);
		}

		_ = writing.ContinueWith(
			t =>
			{
				lock (this.gate)
				{
					this.preparations.Remove(t);
				}
			},
			TaskScheduler.Default);
	}

	/// <summary>
	/// Writes the body of a transfer on a file, then hands the transfer to the system. The app may be leaving the screen:
	/// the system is asked the time to end.
	/// </summary>
	/// <param name="owner">The coordinator.</param>
	/// <param name="transfer">The transfer.</param>
	/// <param name="hold">What <see cref="Hold"/> gave.</param>
	/// <param name="newAttempt">Whether an attempt starts.</param>
	/// <param name="upload">The resumable upload, or <see langword="null"/>.</param>
	/// <returns>A task that completes when handed.</returns>
	private async Task WriteAndStartAsync(TransferCoordinator owner, PendingTransfer transfer, CancellationTokenSource hold, bool newAttempt, ResumableSession? upload)
	{
		using var time = new BackgroundTime();
		try
		{
			string contentType;
			await this.writeTurn.WaitAsync(hold.Token).ConfigureAwait(false);
			try
			{
				(BodyStream body, contentType) = BodyStream.Open(transfer.Request, upload);
				await using (body.ConfigureAwait(false))
				{
					await body.WriteToAsync(transfer.Files.Work, hold.Token).ConfigureAwait(false);
				}
			}
			finally
			{
				this.writeTurn.Release();
			}

			this.StartTask(owner, transfer, hold, newAttempt, upload, transfer.Files.Work, contentType);
		}
		catch (OperationCanceledException)
		{
			// Stopped by the app
		}
		catch (Exception exception)
		{
			TransferErrorKind kind = exception is IOException or UnauthorizedAccessException ? TransferErrorKind.LocalFile : TransferErrorKind.Unknown;
			this.Fail(owner, transfer.Id, hold, newAttempt, new TransferError(kind, exception.Message));
		}
	}

	/// <summary>
	/// Creates the task of a transfer held and hands it to the system.
	/// </summary>
	/// <param name="owner">The coordinator.</param>
	/// <param name="transfer">The transfer.</param>
	/// <param name="hold">What <see cref="Hold"/> gave.</param>
	/// <param name="newAttempt">Whether an attempt starts.</param>
	/// <param name="upload">The resumable upload, or <see langword="null"/>.</param>
	/// <param name="bodyFile">The file of the body, or <see langword="null"/>.</param>
	/// <param name="contentType">The type of the body, or <see langword="null"/>.</param>
	private void StartTask(TransferCoordinator owner, PendingTransfer transfer, CancellationTokenSource hold, bool newAttempt, ResumableSession? upload, string? bodyFile, string? contentType)
	{
		NSUrlSessionTask? task;
		try
		{
			task = this.CreateTask(transfer, upload, bodyFile, contentType);
		}
		catch (Exception exception)
		{
			// A file of the device, or the code of the app that changes the request
			TransferErrorKind kind = exception is IOException or UnauthorizedAccessException or ArgumentException ? TransferErrorKind.LocalFile : TransferErrorKind.Unknown;
			this.Fail(owner, transfer.Id, hold, newAttempt, new TransferError(kind, exception.Message));
			return;
		}

		task.TaskDescription = transfer.Id;
		if (newAttempt && transfer.NextAttemptAt is DateTimeOffset at && at > DateTimeOffset.UtcNow)
		{
			task.EarliestBeginDate = (NSDate)at.UtcDateTime;
		}

		lock (this.gate)
		{
			// Paused, canceled or ended meanwhile: not sent
			if (!this.Release(transfer.Id, hold) || !(newAttempt ? owner.TryBeginAttempt(transfer.Id, false, false, transfer.NextAttemptAt) : owner.FindPending(transfer.Id) != null))
			{
				task.Cancel();
				return;
			}

			this.tasks[transfer.Id] = task;
			if (upload != null)
			{
				this.uploads[transfer.Id] = upload;
			}

			task.Resume();
		}

		if (newAttempt)
		{
			owner.RaiseUpdated(transfer.Id);
		}
	}

	/// <summary>
	/// Creates the task of a transfer.
	/// </summary>
	/// <param name="transfer">The transfer.</param>
	/// <param name="upload">The resumable upload, or <see langword="null"/>.</param>
	/// <param name="bodyFile">The file of the body, or <see langword="null"/>.</param>
	/// <param name="contentType">The type of the body, or <see langword="null"/>.</param>
	/// <returns>The task, not started.</returns>
	/// <exception cref="IOException">A file of the device cannot be read.</exception>
	private NSUrlSessionTask CreateTask(PendingTransfer transfer, ResumableSession? upload, string? bodyFile, string? contentType)
	{
		TransferRequest request = transfer.Request;
		var message = new NSMutableUrlRequest(new NSUrl((upload?.Target ?? request.Uri).AbsoluteUri))
		{
			HttpMethod = upload?.Method ?? request.EffectiveMethod,
			AllowsCellularAccess = request.AllowMeteredNetwork,
		};
		if (!request.AllowMeteredNetwork && OperatingSystem.IsIOSVersionAtLeast(13))
		{
			message.AllowsExpensiveNetworkAccess = false;
		}

		var headers = new NSMutableDictionary();
		foreach ((string name, string value) in upload?.Headers() ?? request.Headers)
		{
			if (request.Multipart == null || !name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
			{
				headers[name] = new NSString(value);
			}
		}

		bool sendsFile = upload == null ? request.Kind == TransferKind.Upload : upload.Step == ResumableStep.Send;
		if (!string.IsNullOrEmpty(contentType) && (upload == null || sendsFile))
		{
			headers["Content-Type"] = new NSString(contentType);
		}

		if (request.AcceptCompressedResponse)
		{
			headers["Accept-Encoding"] = new NSString("gzip, deflate");
		}

		message.Headers = headers;
		if (request.Kind == TransferKind.Upload)
		{
			// What the request before left of its response
			TransferStore.TryDelete(transfer.Files.Response + ".part");
		}

		if (sendsFile)
		{
			if (!File.Exists(bodyFile))
			{
				throw new FileNotFoundException("The file of the body is missing.");
			}

			this.options.Ios.ConfigureRequest?.Invoke(message, request);
			return this.session!.CreateUploadTask(message, NSUrl.FromFilename(bodyFile));
		}

		string resume = transfer.Files.Resume;
		if (upload == null && request.CanResumeDownload && File.Exists(resume) && NSData.FromFile(resume) is NSData resumeData)
		{
			// Used once: data the system refuses must not fail every attempt (an error gives new ones)
			TransferStore.TryDelete(resume);
			return this.session!.CreateDownloadTask(resumeData);
		}

		byte[]? body = upload != null ? null : request.Body ?? (bodyFile != null ? File.ReadAllBytes(bodyFile) : null);
		if (body != null)
		{
			message.Body = NSData.FromArray(body);
		}

		this.options.Ios.ConfigureRequest?.Invoke(message, request);
		return this.session!.CreateDownloadTask(message);
	}

	/// <summary>
	/// Tells whether a task is an old one of its transfer (a new task took its place).
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="task">The task.</param>
	/// <returns><see langword="true"/> when old.</returns>
	private bool IsStale(string id, NSUrlSessionTask task)
	{
		lock (this.gate)
		{
			return this.tasks.TryGetValue(id, out NSUrlSessionTask? current) && current.TaskIdentifier != task.TaskIdentifier;
		}
	}

	/// <summary>
	/// Shows the transfers that cannot move now for lack of a network they may use as waiting for it, and those whose
	/// network came back as queued (the background session never tells it).
	/// </summary>
	private void RefreshNetworkStates()
	{
		if (this.coordinator is not TransferCoordinator owner)
		{
			return;
		}

		// Asked to the system once, not for every transfer
		bool any = this.network.IsAvailable(true);
		bool unmetered = any && this.network.IsAvailable(false);
		foreach (PendingTransfer transfer in owner.GetPending())
		{
			if (transfer.NeedsAuthorization || transfer.Request.AllowMeteredNetwork ? any : unmetered)
			{
				owner.ClearWaitingForNetwork(transfer.Id);
			}
			else if (!transfer.NeedsAuthorization && transfer.State is TransferState.Queued or TransferState.Running)
			{
				owner.SetWaitingForNetwork(transfer.Id);
			}
		}
	}

	/// <summary>
	/// Ends the attempt of a transfer held that could not be handed to the system.
	/// </summary>
	/// <param name="owner">The coordinator.</param>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="hold">What <see cref="Hold"/> gave.</param>
	/// <param name="newAttempt">Whether the attempt did not start yet.</param>
	/// <param name="error">The error.</param>
	private void Fail(TransferCoordinator owner, string id, CancellationTokenSource hold, bool newAttempt, TransferError error)
	{
		if (hold.IsCancellationRequested)
		{
			return;
		}

		lock (this.gate)
		{
			this.uploads.Remove(id);
		}

		if (!newAttempt || owner.TryBeginAttempt(id, false))
		{
			owner.CompleteAttempt(id, new TransferOutcome(null, null, error));
		}

		this.Release(id, hold);
	}

	/// <summary>
	/// The time asked to the system to end a work when the app leaves the screen, given back when disposed.
	/// </summary>
	private sealed class BackgroundTime : IDisposable
	{
		/// <summary>
		/// The id of the system.
		/// </summary>
		private nint id;

		/// <summary>
		/// Initializes a new instance of the <see cref="BackgroundTime"/> class.
		/// </summary>
		public BackgroundTime()
		{
			this.id = UIApplication.SharedApplication.BeginBackgroundTask("backgroundtransfer", this.Dispose);
		}

		/// <summary>
		/// Gives the time back (also when the system ends it).
		/// </summary>
		public void Dispose()
		{
			nint current = Interlocked.Exchange(ref this.id, UIApplication.BackgroundTaskInvalid);
			if (current != UIApplication.BackgroundTaskInvalid)
			{
				UIApplication.SharedApplication.EndBackgroundTask(current);
			}
		}
	}
}
