// --------------------------------------------------------------------------------------------------------------------
// File:        TransferCoordinatorTests.cs
// Project:     Plugin.Maui.BackgroundTransfer.Tests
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

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Plugin.Maui.BackgroundTransfer.Core;

namespace Plugin.Maui.BackgroundTransfer.Tests;

/// <summary>
/// Tests of the coordinator with the managed loop in the process against a real server: the queue, the delivery to the
/// app, the retries, the network, the transfers at the same time, pause, resume, cancel and the restart of the app.
/// </summary>
public sealed class TransferCoordinatorTests : IAsyncLifetime
{
	/// <summary>
	/// The folder of the files of a test.
	/// </summary>
	private readonly string folder = Path.Combine(Path.GetTempPath(), $"bt-coord-{Guid.NewGuid():N}");

	/// <summary>
	/// The network of the tests.
	/// </summary>
	private readonly FakeNetwork network = new();

	/// <summary>
	/// The handler of the app.
	/// </summary>
	private readonly RecordingHandler handler = new();

	/// <summary>
	/// The handler of the app that renews the authorizations, in place of the other, when set.
	/// </summary>
	private AuthorizingHandler? authorizing;

	/// <summary>
	/// The notifications shown.
	/// </summary>
	private readonly RecordingNotifier notifier = new();

	/// <summary>
	/// The platforms started, stopped at the end.
	/// </summary>
	private readonly List<InProcessTransferPlatform> platforms = [];

	/// <summary>
	/// The server.
	/// </summary>
	private TestServer server = null!;

	/// <summary>
	/// Starts the server.
	/// </summary>
	/// <returns>A task.</returns>
	public async ValueTask InitializeAsync()
	{
		Directory.CreateDirectory(this.folder);
		this.server = await TestServer.StartAsync();
	}

	/// <summary>
	/// Stops everything and deletes the files.
	/// </summary>
	/// <returns>A task.</returns>
	public async ValueTask DisposeAsync()
	{
		foreach (InProcessTransferPlatform platform in this.platforms)
		{
			await platform.DisposeAsync();
		}

		await this.server.DisposeAsync();
		Directory.Delete(this.folder, true);
	}

	/// <summary>
	/// An upload enqueued ends: the handler gets the result with the response once, its notification is shown, the event
	/// and the waiters get it; the id cannot be used again until forgotten, then the response of the library goes.
	/// </summary>
	[Fact]
	public async Task Upload_DeliveredOnce()
	{
		TransferCoordinator coordinator = this.Create();
		var finished = new ConcurrentBag<TransferResult>();
		coordinator.TransferFinished += (_, r) => finished.Add(r);
		TransferRequest request = this.Upload("up-1", new byte[100_000]);

		await coordinator.EnqueueAsync(request);
		TransferResult result = await coordinator.WatchAsync("up-1", Timeout());

		Assert.Equal(TransferState.Completed, result.State);
		Assert.StartsWith("100000;", File.ReadAllText(result.ResponseFilePath!));
		Assert.Equal("up-1", Assert.Single(this.handler.Results).Id);
		Assert.Equal("up-1", Assert.Single(this.notifier.Shown).Id);
		Assert.Single(finished);
		await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.EnqueueAsync(this.Upload("up-1", new byte[1])));

		await coordinator.ForgetAsync("up-1");
		Assert.False(File.Exists(result.ResponseFilePath));
		Assert.Null(await coordinator.GetAsync("up-1"));
	}

	/// <summary>
	/// A busy server (503) is asked again after the pause, and the transfer ends well.
	/// </summary>
	[Fact]
	public async Task Retry_BusyServer()
	{
		this.server.FlakyStatuses.Enqueue(503);
		this.server.FlakyStatuses.Enqueue(503);
		TransferCoordinator coordinator = this.Create();
		var states = new ConcurrentQueue<TransferState>();
		coordinator.TransferUpdated += (_, i) => states.Enqueue(i.State);

		await coordinator.EnqueueAsync(this.Download("flaky", "flaky"));
		TransferResult result = await coordinator.WatchAsync("flaky", Timeout());

		Assert.Equal(TransferState.Completed, result.State);
		Assert.Equal(3, result.Attempts);
		Assert.Contains(TransferState.Retrying, states);
	}

	/// <summary>
	/// An upload sent entirely whose answer does not come is not sent again: it fails telling that the request was sent,
	/// so the app can check the server.
	/// </summary>
	[Fact]
	public async Task Upload_SentNotRepeated()
	{
		TransferCoordinator coordinator = this.Create(new BackgroundTransferOptions { ResponseTimeout = TimeSpan.FromSeconds(1) });

		await coordinator.EnqueueAsync(this.Upload("late", new byte[1000], "slow-answer"));
		TransferResult result = await coordinator.WatchAsync("late", Timeout());

		Assert.Equal(TransferState.Failed, result.State);
		Assert.True(result.Error!.RequestFullySent);
		Assert.Equal(1, this.server.Hits["/slow-answer"]);
	}

	/// <summary>
	/// Without a network the transfer waits, and starts by itself when the network comes back.
	/// </summary>
	[Fact]
	public async Task Network_WaitsAndStarts()
	{
		this.network.Available = false;
		TransferCoordinator coordinator = this.Create();

		await coordinator.EnqueueAsync(this.Download("wait", "file"));
		await WaitUntil(async () => (await coordinator.GetAsync("wait"))?.State == TransferState.WaitingForNetwork);
		this.network.Set(true);
		TransferResult result = await coordinator.WatchAsync("wait", Timeout());

		Assert.Equal(TransferState.Completed, result.State);
		Assert.Equal(this.server.FileContent, File.ReadAllBytes(result.ResponseFilePath!));
	}

	/// <summary>
	/// A wait for the network longer than the time of the retries fails as expired.
	/// </summary>
	[Fact]
	public async Task Network_Expired()
	{
		this.network.Available = false;
		TransferCoordinator coordinator = this.Create(new BackgroundTransferOptions { DefaultRetryPolicy = new TransferRetryPolicy { MaxRetryDuration = TimeSpan.FromMilliseconds(500) } });

		await coordinator.EnqueueAsync(this.Download("expire", "file"));
		TransferResult result = await coordinator.WatchAsync("expire", Timeout());

		Assert.Equal(TransferState.Failed, result.State);
		Assert.Equal(TransferErrorKind.Expired, result.Error?.Kind);
	}

	/// <summary>
	/// Only a metered network, and the transfer may not use it: it waits.
	/// </summary>
	[Fact]
	public async Task Network_MeteredNotAllowed()
	{
		this.network.MeteredOnly = true;
		TransferCoordinator coordinator = this.Create();
		var request = new TransferRequest("metered", TransferKind.Download, this.server.At("file")) { ResponseFilePath = this.PathOf("m"), AllowMeteredNetwork = false };

		await coordinator.EnqueueAsync(request);
		await WaitUntil(async () => (await coordinator.GetAsync("metered"))?.State == TransferState.WaitingForNetwork);

		Assert.False(this.server.Hits.ContainsKey("/file"));
	}

	/// <summary>
	/// At most the transfers of the options move at the same time.
	/// </summary>
	[Fact]
	public async Task Concurrency_Limited()
	{
		TransferCoordinator coordinator = this.Create(new BackgroundTransferOptions { MaxConcurrentTransfers = 2 });

		for (int i = 0; i < 6; i++)
		{
			await coordinator.EnqueueAsync(this.Download($"hold-{i}", "hold"));
		}

		for (int i = 0; i < 6; i++)
		{
			Assert.Equal(TransferState.Completed, (await coordinator.WatchAsync($"hold-{i}", Timeout())).State);
		}

		Assert.Equal(2, this.server.MaxConcurrent);
	}

	/// <summary>
	/// A download paused keeps its part and goes on from there when resumed.
	/// </summary>
	[Fact]
	public async Task PauseAndResume()
	{
		TransferCoordinator coordinator = this.Create();
		TransferRequest request = this.Download("pause", "slow-file");

		await coordinator.EnqueueAsync(request);
		await WaitUntil(async () => (await coordinator.GetAsync("pause"))?.Progress.BytesTransferred > 100_000);
		Assert.True(await coordinator.PauseAsync("pause"));
		Assert.Equal(TransferState.Paused, (await coordinator.GetAsync("pause"))!.State);
		Assert.True(File.Exists(request.ResponseFilePath + ".part"));

		Assert.True(await coordinator.ResumeAsync("pause"));
		TransferResult result = await coordinator.WatchAsync("pause", Timeout());

		Assert.Equal(TransferState.Completed, result.State);
		Assert.Equal(this.server.FileContent, File.ReadAllBytes(request.ResponseFilePath!));
	}

	/// <summary>
	/// A transfer canceled stops, its part goes, and the app is told it was canceled.
	/// </summary>
	[Fact]
	public async Task Cancel_DeletesPart()
	{
		TransferCoordinator coordinator = this.Create();
		TransferRequest request = this.Download("cancel", "slow-file");

		await coordinator.EnqueueAsync(request);
		await WaitUntil(async () => (await coordinator.GetAsync("cancel"))?.Progress.BytesTransferred > 100_000);
		Assert.True(await coordinator.CancelAsync("cancel"));
		TransferResult result = await coordinator.WatchAsync("cancel", Timeout());

		Assert.Equal(TransferState.Cancelled, result.State);
		Assert.False(File.Exists(request.ResponseFilePath + ".part"));
		Assert.False(File.Exists(request.ResponseFilePath));
		Assert.False(await coordinator.CancelAsync("cancel"));
	}

	/// <summary>
	/// The app closed: a new start follows the transfers left (one waiting starts, one ended and not delivered is
	/// delivered).
	/// </summary>
	[Fact]
	public async Task Restart_ContinuesAndDelivers()
	{
		this.network.Available = false;
		TransferCoordinator first = this.Create();
		await first.EnqueueAsync(this.Download("left", "file"));
		await WaitUntil(async () => (await first.GetAsync("left"))?.State == TransferState.WaitingForNetwork);
		await this.platforms[0].DisposeAsync();
		this.platforms.Clear();

		// An outcome written but not delivered when the app closed
		var store = new TransferStore(Path.Combine(this.folder, "store"));
		store.Save(new TransferRecord
		{
			Request = StoredRequest.From(this.Download("undelivered", "file"), new PathRoots(null, null)),
			State = TransferState.Failed,
			Sequence = 99,
			Error = new TransferError(TransferErrorKind.HostUnreachable, "down"),
		});

		this.network.Available = true;
		TransferCoordinator second = this.Create();
		TransferResult left = await second.WatchAsync("left", Timeout());
		await WaitUntil(() => Task.FromResult(this.handler.Results.Any(r => r.Id == "undelivered")));

		Assert.Equal(TransferState.Completed, left.State);
		Assert.Equal(TransferErrorKind.HostUnreachable, this.handler.Results.Single(r => r.Id == "undelivered").Error?.Kind);
	}

	/// <summary>
	/// A transfer forgotten by the handler while it is delivered leaves no record behind.
	/// </summary>
	[Fact]
	public async Task Forget_InTheHandler()
	{
		TransferCoordinator coordinator = this.Create();
		var watched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		this.handler.OnResult = async r =>
		{
			await watched.Task;
			await coordinator.ForgetAsync(r.Id);
		};

		await coordinator.EnqueueAsync(this.Upload("forget", new byte[10]));
		Task<TransferResult> watching = coordinator.WatchAsync("forget", Timeout());
		watched.SetResult();
		TransferResult result = await watching;

		Assert.Equal(TransferState.Completed, result.State);
		Assert.Null(await coordinator.GetAsync("forget"));
		Assert.Empty(Directory.GetFiles(Path.Combine(this.folder, "store"), "*.json"));
	}

	/// <summary>
	/// The system stops the work after the whole upload was sent, while waiting for the answer: the upload is not sent
	/// again (now nor at the next start), it fails telling that it was sent.
	/// </summary>
	[Fact]
	public async Task Stop_AfterSent_NotRepeated()
	{
		TransferCoordinator first = this.Create();
		await first.EnqueueAsync(this.Upload("stop", new byte[50_000], "slow-answer"));
		await WaitUntil(() => Task.FromResult(this.StoreContains("\"RequestSent\":true") && this.server.WasHit("/slow-answer")));

		await this.platforms[0].DisposeAsync();
		this.platforms.Clear();
		TransferResult result = await first.WatchAsync("stop", Timeout());

		Assert.Equal(TransferState.Failed, result.State);
		Assert.Equal(TransferErrorKind.Interrupted, result.Error?.Kind);
		Assert.True(result.Error!.RequestFullySent);

		TransferCoordinator second = this.Create();
		await Task.Delay(500, TestContext.Current.CancellationToken);
		Assert.Equal(TransferState.Failed, (await second.GetAsync("stop"))!.State);
		Assert.Equal(1, this.server.Hits["/slow-answer"]);
	}

	/// <summary>
	/// The same stop for a request that can be repeated: it starts again, not failed.
	/// </summary>
	[Fact]
	public async Task Stop_AfterSent_IdempotentStartsAgain()
	{
		TransferCoordinator coordinator = this.Create();
		TransferRequest upload = this.Upload("again", new byte[50_000], "slow-answer");
		await coordinator.EnqueueAsync(new TransferRequest(upload.Id, upload.Kind, upload.Uri) { BodyFilePath = upload.BodyFilePath, Idempotent = true });
		await WaitUntil(() => Task.FromResult(this.StoreContains("\"RequestSent\":true") && this.server.WasHit("/slow-answer")));

		await this.platforms[0].DisposeAsync();
		this.platforms.Clear();

		TransferInfo info = (await coordinator.GetAsync("again"))!;
		Assert.False(info.State.IsFinished());
		Assert.False(info.Delivered);
	}

	/// <summary>
	/// The process died during an attempt: one whose whole request was sent (and cannot be repeated) fails and is
	/// delivered; one not sent yet starts again and ends.
	/// </summary>
	[Fact]
	public async Task ProcessDeath_SentFailsOthersStartAgain()
	{
		var store = new TransferStore(Path.Combine(this.folder, "store"));
		var roots = new PathRoots(null, null);
		store.Save(new TransferRecord { Request = StoredRequest.From(this.Upload("sent", new byte[10], "never"), roots), State = TransferState.Running, Sequence = 1, Attempt = 1, RequestSent = true });
		store.Save(new TransferRecord { Request = StoredRequest.From(this.Upload("notsent", new byte[10]), roots), State = TransferState.Running, Sequence = 2, Attempt = 1 });

		TransferCoordinator coordinator = this.Create();
		TransferResult sent = await coordinator.WatchAsync("sent", Timeout());
		TransferResult notSent = await coordinator.WatchAsync("notsent", Timeout());

		Assert.Equal(TransferState.Failed, sent.State);
		Assert.True(sent.Error!.RequestFullySent);
		Assert.Equal(TransferErrorKind.Interrupted, sent.Error.Kind);
		Assert.False(this.server.Hits.ContainsKey("/never"));
		Assert.Equal(TransferState.Completed, notSent.State);
		Assert.Equal(1, notSent.Attempts);
	}

	/// <summary>
	/// A handler that fails is not the end of the delivery: no notification, not delivered, and tried again later; then
	/// delivered once.
	/// </summary>
	[Fact]
	public async Task Delivery_HandlerFails_TriedAgain()
	{
		TransferCoordinator coordinator = this.Create();
		coordinator.DeliveryRetryDelay = TimeSpan.FromSeconds(1);
		int calls = 0;
		this.handler.OnResult = _ => Interlocked.Increment(ref calls) == 1 ? throw new IOException("storage not ready") : Task.CompletedTask;

		await coordinator.EnqueueAsync(this.Upload("retry-delivery", new byte[10]));
		await WaitUntil(() => Task.FromResult(Volatile.Read(ref calls) >= 1));
		await Task.Delay(100, TestContext.Current.CancellationToken);
		Assert.Empty(this.notifier.Shown);

		await WaitUntil(async () => (await coordinator.GetAsync("retry-delivery"))!.Delivered);
		Assert.Equal(2, calls);
		Assert.Single(this.notifier.Shown);
	}

	/// <summary>
	/// A handler that always fails: the outcome is delivered anyway after 3 tries.
	/// </summary>
	[Fact]
	public async Task Delivery_AlwaysFails_DeliveredAfterThree()
	{
		TransferCoordinator coordinator = this.Create();
		coordinator.DeliveryRetryDelay = TimeSpan.Zero;
		int calls = 0;
		this.handler.OnResult = _ =>
		{
			Interlocked.Increment(ref calls);
			throw new IOException("broken");
		};

		await coordinator.EnqueueAsync(this.Upload("broken", new byte[10]));
		Task<TransferResult> watching = coordinator.WatchAsync("broken", Timeout());

		// Each public call gives the failed delivery its next try (its pause is zero here)
		await WaitUntil(async () => (await coordinator.GetAsync("broken"))!.Delivered);
		TransferResult result = await watching;

		Assert.Equal(TransferState.Completed, result.State);
		Assert.Equal(3, calls);
	}

	/// <summary>
	/// An upload refused with 401 asks the app the new token and is sent again, not counted as an attempt, also with a
	/// policy without retries: the header given replaces the old one (whatever its case), the others stay.
	/// </summary>
	[Fact]
	public async Task Authorization_Renewed_SentAgain()
	{
		this.authorizing = new AuthorizingHandler(_ => Bearer("new"));
		TransferCoordinator coordinator = this.Create();
		TransferRequest upload = this.Upload("auth", new byte[1000], "secure-echo");

		await coordinator.EnqueueAsync(new TransferRequest(upload.Id, upload.Kind, upload.Uri)
		{
			BodyFilePath = upload.BodyFilePath,
			Headers = new Dictionary<string, string> { ["authorization"] = "Bearer old", ["X-Test"] = "kept" },
			RetryPolicy = TransferRetryPolicy.None,
		});
		TransferResult result = await coordinator.WatchAsync("auth", Timeout());

		Assert.Equal(TransferState.Completed, result.State);
		Assert.Equal("1000", File.ReadAllText(result.ResponseFilePath!));
		Assert.Equal(1, result.Attempts);
		Assert.Equal(2, this.server.Hits["/secure-echo"]);
		TransferUnauthorized asked = Assert.Single(this.authorizing.Asked);
		Assert.Equal("Bearer old", asked.Request.Headers["authorization"]);
		Assert.Equal(0, asked.Renewals);
		Assert.Equal(["Authorization", "X-Test"], result.Request.Headers.Keys.Order());
	}

	/// <summary>
	/// A 401 is final when the app gives up, and when its handler does not renew authorizations.
	/// </summary>
	/// <param name="renews">Whether the handler renews authorizations (and gives up).</param>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Authorization_GivenUp_Fails(bool renews)
	{
		this.authorizing = renews ? new AuthorizingHandler(_ => null) : null;
		TransferCoordinator coordinator = this.Create();

		await coordinator.EnqueueAsync(this.Upload("refused", new byte[10], "secure-echo"));
		TransferResult result = await coordinator.WatchAsync("refused", Timeout());

		Assert.Equal(TransferState.Failed, result.State);
		Assert.Equal(401, result.Error!.StatusCode);
		Assert.Equal("token expired", File.ReadAllText(result.ResponseFilePath!));
		Assert.Equal(1, this.server.Hits["/secure-echo"]);
	}

	/// <summary>
	/// A token refused also after its renewals does not send the file forever: 3 renewals, then it fails.
	/// </summary>
	[Fact]
	public async Task Authorization_AlwaysRefused_Limited()
	{
		this.authorizing = new AuthorizingHandler(_ => Bearer("wrong"));
		TransferCoordinator coordinator = this.Create();

		await coordinator.EnqueueAsync(this.Upload("wrong", new byte[10], "secure-echo"));
		TransferResult result = await coordinator.WatchAsync("wrong", Timeout());

		Assert.Equal(TransferState.Failed, result.State);
		Assert.Equal([0, 1, 2], this.authorizing.Asked.Select(a => a.Renewals));
		Assert.Equal(4, this.server.Hits["/secure-echo"]);
	}

	/// <summary>
	/// An app that cannot renew now (it throws) is asked again after a pause, without sending the file with the old token
	/// meanwhile; past the attempts of the policy the transfer fails with its 401.
	/// </summary>
	/// <param name="failures">The times the app fails.</param>
	/// <param name="state">How the transfer ends.</param>
	[Theory]
	[InlineData(2, TransferState.Completed)]
	[InlineData(100, TransferState.Failed)]
	public async Task Authorization_NotNow_AskedAgain(int failures, TransferState state)
	{
		int calls = 0;
		this.authorizing = new AuthorizingHandler(_ => Interlocked.Increment(ref calls) <= failures ? throw new HttpRequestException("no network") : Bearer("new"));
		TransferCoordinator coordinator = this.Create(new BackgroundTransferOptions { DefaultRetryPolicy = new TransferRetryPolicy { MaxAttempts = 4 } });

		await coordinator.EnqueueAsync(this.Download("later", "secure-file"));
		TransferResult result = await coordinator.WatchAsync("later", Timeout());

		Assert.Equal(state, result.State);
		Assert.Equal(state == TransferState.Completed ? 3 : 4, calls);
		Assert.Equal(state == TransferState.Completed ? 2 : 1, this.server.Hits["/secure-file"]);
		Assert.Equal(state == TransferState.Completed ? null : 401, result.Error?.StatusCode);
	}

	/// <summary>
	/// The process closed while the app was renewing: the next start asks again, and only then sends.
	/// </summary>
	[Fact]
	public async Task Authorization_ProcessDeath_AskedAtNextStart()
	{
		var store = new TransferStore(Path.Combine(this.folder, "store"));
		store.Save(new TransferRecord
		{
			Request = StoredRequest.From(this.Download("closed", "secure-file"), new PathRoots(null, null)),
			State = TransferState.Retrying,
			NeedsAuthorization = true,
			StatusCode = 401,
		});
		this.authorizing = new AuthorizingHandler(_ => Bearer("new"));

		TransferResult result = await this.Create().WatchAsync("closed", Timeout());

		Assert.Equal(TransferState.Completed, result.State);
		Assert.Single(this.authorizing.Asked);
		Assert.Equal(1, this.server.Hits["/secure-file"]);
	}

	/// <summary>
	/// The transfers refused together are renewed one at a time.
	/// </summary>
	[Fact]
	public async Task Authorization_OneAtATime()
	{
		int now = 0;
		int most = 0;
		this.authorizing = new AuthorizingHandler(_ => Bearer("new"))
		{
			Wait = async () =>
			{
				most = Math.Max(most, Interlocked.Increment(ref now));
				await Task.Delay(50);
				Interlocked.Decrement(ref now);
			},
		};
		TransferCoordinator coordinator = this.Create(new BackgroundTransferOptions { MaxConcurrentTransfers = 4 });

		for (int i = 0; i < 4; i++)
		{
			await coordinator.EnqueueAsync(this.Upload($"many-{i}", new byte[10], "secure-echo"));
		}

		for (int i = 0; i < 4; i++)
		{
			Assert.Equal(TransferState.Completed, (await coordinator.WatchAsync($"many-{i}", Timeout())).State);
		}

		Assert.Equal(1, most);
	}

	/// <summary>
	/// A transfer canceled or paused while the app renews its authorization: the first stays canceled, the second stays
	/// paused and goes on with the new token when resumed.
	/// </summary>
	[Fact]
	public async Task Authorization_CancelAndPauseMeanwhile()
	{
		var go = new TaskCompletionSource();
		this.authorizing = new AuthorizingHandler(_ => Bearer("new")) { Wait = () => go.Task };
		TransferCoordinator coordinator = this.Create();

		await coordinator.EnqueueAsync(this.Upload("paused", new byte[10], "secure-echo"));
		await WaitUntil(() => Task.FromResult(this.authorizing.Asked.Any(a => a.Request.Id == "paused")));
		await coordinator.EnqueueAsync(this.Upload("canceled", new byte[10], "secure-echo"));
		await WaitUntil(async () => (await coordinator.GetAsync("canceled"))!.State == TransferState.Retrying);
		Assert.True(await coordinator.PauseAsync("paused"));
		Assert.True(await coordinator.CancelAsync("canceled"));
		go.SetResult();
		await Task.Delay(300, TestContext.Current.CancellationToken);

		Assert.Equal(TransferState.Paused, (await coordinator.GetAsync("paused"))!.State);
		Assert.Equal(TransferState.Cancelled, (await coordinator.GetAsync("canceled"))!.State);
		Assert.Equal(2, this.server.Hits["/secure-echo"]);
		Assert.True(await coordinator.ResumeAsync("paused"));
		Assert.Equal(TransferState.Completed, (await coordinator.WatchAsync("paused", Timeout())).State);
		Assert.Single(this.authorizing.Asked);
	}

	/// <summary>
	/// The transfers enqueued without a network, with the network back but every place taken, are queued: they do not
	/// expire as if the network were still missing.
	/// </summary>
	[Fact]
	public async Task Network_BackButNoPlaces_DoesNotExpire()
	{
		this.network.Available = false;
		TransferCoordinator coordinator = this.Create(new BackgroundTransferOptions { MaxConcurrentTransfers = 1, DefaultRetryPolicy = new TransferRetryPolicy { MaxRetryDuration = TimeSpan.FromSeconds(1) } });
		await coordinator.EnqueueAsync(this.Download("first", "slow-file"));
		await coordinator.EnqueueAsync(this.Download("second", "file"));
		await WaitUntil(async () => (await coordinator.GetAllAsync()).All(t => t.State == TransferState.WaitingForNetwork));

		this.network.Set(true);

		Assert.Equal(TransferState.Completed, (await coordinator.WatchAsync("first", Timeout())).State);
		Assert.Equal(TransferState.Completed, (await coordinator.WatchAsync("second", Timeout())).State);
	}

	/// <summary>
	/// A transfer canceled in the moment it starts (here in the event of its start) is not sent.
	/// </summary>
	[Fact]
	public async Task Cancel_WhileStarting_NotSent()
	{
		TransferCoordinator coordinator = this.Create();
		coordinator.TransferUpdated += (_, i) =>
		{
			if (i.State == TransferState.Running)
			{
				_ = coordinator.CancelAsync(i.Id);
			}
		};

		await coordinator.EnqueueAsync(this.Upload("starting", new byte[10]));
		TransferResult result = await coordinator.WatchAsync("starting", Timeout());
		await Task.Delay(300, TestContext.Current.CancellationToken);

		Assert.Equal(TransferState.Cancelled, result.State);
		Assert.False(this.server.Hits.ContainsKey("/echo"));
	}

	/// <summary>
	/// An upload paused after its whole request was sent is not sent again when resumed: it fails telling it, as when the
	/// system stops it.
	/// </summary>
	[Fact]
	public async Task Pause_AfterSent_ResumeDoesNotRepeat()
	{
		TransferCoordinator coordinator = this.Create();
		await coordinator.EnqueueAsync(this.Upload("paused-late", new byte[50_000], "slow-answer"));
		await WaitUntil(() => Task.FromResult(this.StoreContains("\"RequestSent\":true") && this.server.WasHit("/slow-answer")));

		Assert.True(await coordinator.PauseAsync("paused-late"));
		Assert.False(await coordinator.ResumeAsync("paused-late"));
		TransferResult result = await coordinator.WatchAsync("paused-late", Timeout());

		Assert.Equal(TransferState.Failed, result.State);
		Assert.True(result.Error!.RequestFullySent);
		Assert.Equal(1, this.server.Hits["/slow-answer"]);
	}

	/// <summary>
	/// The cookies of a transfer do not go with the next ones (perhaps of another user).
	/// </summary>
	[Fact]
	public async Task Cookies_NotShared()
	{
		TransferCoordinator coordinator = this.Create();
		foreach (string id in new[] { "one", "two" })
		{
			await coordinator.EnqueueAsync(this.Download(id, "cookie"));
			TransferResult result = await coordinator.WatchAsync(id, Timeout());
			Assert.Equal(string.Empty, File.ReadAllText(result.ResponseFilePath!));
		}
	}

	/// <summary>
	/// An error does not overwrite the file of the app (e.g. a good copy downloaded before): its body is on another file,
	/// deleted when the transfer is forgotten.
	/// </summary>
	[Fact]
	public async Task Download_Error_KeepsFileOfTheApp()
	{
		TransferCoordinator coordinator = this.Create();
		TransferRequest request = this.Download("copy", "secure-file");
		await File.WriteAllTextAsync(request.ResponseFilePath!, "good copy", TestContext.Current.CancellationToken);

		await coordinator.EnqueueAsync(request);
		TransferResult result = await coordinator.WatchAsync("copy", Timeout());

		Assert.Equal(TransferState.Failed, result.State);
		Assert.Equal("good copy", File.ReadAllText(request.ResponseFilePath!));
		Assert.Equal("token expired", File.ReadAllText(result.ResponseFilePath!));
		await coordinator.ForgetAsync("copy");
		Assert.False(File.Exists(result.ResponseFilePath));
		Assert.True(File.Exists(request.ResponseFilePath));
	}

	/// <summary>
	/// Retries without end do not break the waits for the network.
	/// </summary>
	[Fact]
	public async Task Network_RetriesWithoutEnd()
	{
		this.network.Available = false;
		TransferCoordinator coordinator = this.Create(new BackgroundTransferOptions { DefaultRetryPolicy = new TransferRetryPolicy { MaxRetryDuration = TimeSpan.MaxValue } });
		await coordinator.EnqueueAsync(this.Download("forever", "file"));
		await WaitUntil(async () => (await coordinator.GetAsync("forever"))?.State == TransferState.WaitingForNetwork);

		this.network.Set(true);

		Assert.Equal(TransferState.Completed, (await coordinator.WatchAsync("forever", Timeout())).State);
	}

	/// <summary>
	/// A download cut is not resumed where the bytes on file would not match: compressed (the range counts the compressed
	/// bytes), or a range that is not the one asked. It starts again and the file is right.
	/// </summary>
	/// <param name="path">The path of the server.</param>
	[Theory]
	[InlineData("gzip-cut")]
	[InlineData("wrong-range")]
	public async Task Resume_BytesNotMatching_StartsAgain(string path)
	{
		TransferCoordinator coordinator = this.Create();
		TransferRequest request = this.Download("cut", path);

		await coordinator.EnqueueAsync(request);
		TransferResult result = await coordinator.WatchAsync("cut", Timeout());

		Assert.Equal(TransferState.Completed, result.State);
		Assert.Equal(this.server.FileContent, File.ReadAllBytes(request.ResponseFilePath!));
	}

	/// <summary>
	/// What a transfer forgotten left to resume it is not used by the next one with the same file (perhaps of another
	/// address).
	/// </summary>
	[Fact]
	public async Task Forget_DeletesWhatResumes()
	{
		TransferCoordinator coordinator = this.CreateWith(new CountingPlatform());
		TransferRequest request = this.Download("old", "file");
		await coordinator.EnqueueAsync(request);
		string[] left = [coordinator.FilesFor("old")!.Resume, request.ResponseFilePath + ".part", request.ResponseFilePath + ".part.validator"];
		Directory.CreateDirectory(Path.GetDirectoryName(left[0])!);
		coordinator.TryBeginAttempt("old", true);
		coordinator.CompleteAttempt("old", new TransferOutcome(404, null, new TransferError(TransferErrorKind.HttpStatus, "gone", 404, true)));
		foreach (string file in left)
		{
			File.WriteAllText(file, "left");
		}

		await coordinator.ForgetAsync("old");
		Assert.DoesNotContain(left, File.Exists);

		// Left by another version, or by an app that never forgot it
		File.WriteAllText(left[0], "left");
		await coordinator.EnqueueAsync(this.Download("old", "file"));
		Assert.False(File.Exists(left[0]));
	}

	/// <summary>
	/// A delivery that failed is tried again by itself, also when nobody calls the manager.
	/// </summary>
	[Fact]
	public async Task Delivery_HandlerFails_TriedAgainByItself()
	{
		TransferCoordinator coordinator = this.Create();
		coordinator.DeliveryRetryDelay = TimeSpan.FromMilliseconds(100);
		int calls = 0;
		this.handler.OnResult = _ => Interlocked.Increment(ref calls) == 1 ? throw new IOException("storage not ready") : Task.CompletedTask;

		await coordinator.EnqueueAsync(this.Upload("alone", new byte[10]));
		TransferResult result = await coordinator.WatchAsync("alone", Timeout());

		Assert.Equal(TransferState.Completed, result.State);
		Assert.Equal(2, calls);
	}

	/// <summary>
	/// An event handler of the app that throws does not break the transfer nor who waits for it.
	/// </summary>
	[Fact]
	public async Task Events_HandlerThrows_TransferGoesOn()
	{
		TransferCoordinator coordinator = this.Create();
		coordinator.TransferUpdated += (_, i) =>
		{
			if (i.State == TransferState.Running)
			{
				throw new InvalidOperationException("bug of the app");
			}
		};
		coordinator.TransferFinished += (_, _) => throw new InvalidOperationException("bug of the app");

		await coordinator.EnqueueAsync(this.Download("events", "file"));
		TransferResult result = await coordinator.WatchAsync("events", Timeout());

		Assert.Equal(TransferState.Completed, result.State);
		Assert.Equal(1, result.Attempts);
	}

	/// <summary>
	/// An upload redirected with its body (307) sends the whole body to the new address, and its progress does not pass
	/// the total.
	/// </summary>
	[Fact]
	public async Task Upload_Redirected_BodySentAgain()
	{
		TransferCoordinator coordinator = this.Create();
		long most = 0;
		coordinator.TransferUpdated += (_, i) => most = Math.Max(most, i.Progress.BytesTransferred);

		await coordinator.EnqueueAsync(this.Upload("moved", new byte[300_000], "moved"));
		TransferResult result = await coordinator.WatchAsync("moved", Timeout());

		Assert.Equal(TransferState.Completed, result.State);
		Assert.StartsWith("300000;", File.ReadAllText(result.ResponseFilePath!));
		Assert.Equal(300_000, most);
	}

	/// <summary>
	/// A transfer whose pause is over while every place is taken waits without keeping the processor busy.
	/// </summary>
	[Fact]
	public async Task Loop_PauseOverWithoutPlaces_DoesNotSpin()
	{
		var time = new CountingTimeProvider();
		var options = new BackgroundTransferOptions { MaxConcurrentTransfers = 1, DefaultRetryPolicy = new TransferRetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(50) } };
		this.server.FlakyStatuses.Enqueue(503);
		TransferCoordinator coordinator = this.Create(options, time);

		await coordinator.EnqueueAsync(this.Download("retried", "flaky"));
		await coordinator.EnqueueAsync(this.Download("long", "slow-answer-file"));
		await WaitUntil(async () => (await coordinator.GetAsync("long"))?.State == TransferState.Running
			&& (await coordinator.GetAsync("retried"))?.State == TransferState.Retrying);
		await Task.Delay(200, TestContext.Current.CancellationToken);
		long before = time.Reads;
		await Task.Delay(1000, TestContext.Current.CancellationToken);

		Assert.InRange(time.Reads - before, 0, 20);
	}

	/// <summary>
	/// A record that cannot be read now (e.g. the device not unlocked yet) is not deleted, and does not stop the others.
	/// </summary>
	[Fact]
	public void Store_UnreadableNow_Kept()
	{
		if (OperatingSystem.IsWindows())
		{
			Assert.Skip("File modes of Unix.");
			return;
		}

		var store = new TransferStore(Path.Combine(this.folder, "store"));
		store.Save(new TransferRecord { Request = StoredRequest.From(this.Download("locked", "file"), new PathRoots(null, null)) });
		string file = Directory.GetFiles(store.Folder, "*.json").Single();
		File.SetUnixFileMode(file, UnixFileMode.None);
		store.Save(new TransferRecord { Request = StoredRequest.From(this.Download("fine", "file"), new PathRoots(null, null)) });

		Assert.Equal("fine", Assert.Single(store.LoadAll()).Id);
		File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
		Assert.Equal(2, store.LoadAll().Count);
	}

	/// <summary>
	/// Gives the header of a token.
	/// </summary>
	/// <param name="token">The token.</param>
	/// <returns>The headers.</returns>
	private static Dictionary<string, string> Bearer(string token) => new() { ["Authorization"] = $"Bearer {token}" };

	/// <summary>
	/// The time a test may wait.
	/// </summary>
	/// <returns>The token.</returns>
	private static CancellationToken Timeout() => new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token;

	/// <summary>
	/// Waits for a condition.
	/// </summary>
	/// <param name="condition">The condition.</param>
	/// <returns>A task that completes when it holds.</returns>
	private static async Task WaitUntil(Func<Task<bool>> condition)
	{
		for (int i = 0; i < 400 && !await condition(); i++)
		{
			await Task.Delay(50);
		}

		Assert.True(await condition());
	}

	/// <summary>
	/// An empty queue starts no background work at the start (no work, no notification); one with a transfer left starts
	/// it.
	/// </summary>
	[Fact]
	public async Task Start_EmptyQueue_NoWork()
	{
		var empty = new CountingPlatform();
		this.CreateWith(empty).EnsureStarted();
		Assert.Equal(0, empty.Kicks);

		TransferCoordinator first = this.CreateWith(new CountingPlatform());
		await first.EnqueueAsync(this.Upload("left", [1]));

		var restarted = new CountingPlatform();
		this.CreateWith(restarted).EnsureStarted();
		Assert.Equal(1, restarted.Kicks);
	}

	/// <summary>
	/// A resumable upload paused goes on from the bytes the server has, also with a new process, and the app gets the
	/// address of the upload.
	/// </summary>
	[Fact]
	public async Task Resumable_PausedAndResumedAfterRestart()
	{
		byte[] content = RandomNumberGenerator.GetBytes(3_000_000);
		this.server.UploadPause = TimeSpan.FromMilliseconds(100);
		TransferCoordinator coordinator = this.Create();
		await coordinator.EnqueueAsync(this.ResumableUpload("big", content));
		await WaitUntilAsync(async () => (await coordinator.GetAsync("big"))!.Progress.BytesTransferred > 300_000 && this.server.HasUploadedBytes);
		Assert.True(await coordinator.PauseAsync("big"));
		await this.platforms[^1].DisposeAsync();
		this.platforms.RemoveAt(this.platforms.Count - 1);
		this.server.UploadPause = TimeSpan.Zero;

		TransferCoordinator restarted = this.Create();
		Assert.True(await restarted.ResumeAsync("big"));
		TransferResult result = await restarted.WatchAsync("big", TestContext.Current.CancellationToken);

		Assert.True(result.Succeeded);
		var upload = Assert.Single(this.server.Uploads);
		Assert.Equal(content, upload.Value.Content.ToArray());
		Assert.Equal(this.server.At("files/" + upload.Key), result.UploadUri);
		Assert.True(this.server.UploadRequests.Last(r => r.Method == "PATCH").Offset > 0);
	}

	/// <summary>
	/// A connection cut and an upload still held by the server (423) are tried again by themselves, from where they were;
	/// a token expired half way is renewed, and the same upload goes on.
	/// </summary>
	[Fact]
	public async Task Resumable_CutLockedAndUnauthorized()
	{
		byte[] content = RandomNumberGenerator.GetBytes(3_000_000);
		this.server.CutUploadAfter = 500_000;
		this.server.UploadStatuses["HEAD"] = new Queue<int>([423, 401]);
		this.server.SecureUploads = true;
		this.server.ValidToken = "old";
		var app = new AuthorizingHandler(_ =>
		{
			this.server.ValidToken = "new";
			return new Dictionary<string, string> { ["Authorization"] = "Bearer new" };
		});
		this.authorizing = app;
		TransferCoordinator coordinator = this.Create();
		await coordinator.EnqueueAsync(this.ResumableUpload("big", content, "Bearer old"));
		TransferResult result = await coordinator.WatchAsync("big", TestContext.Current.CancellationToken);

		Assert.True(result.Succeeded, result.Error?.ToString());
		Assert.Equal(content, Assert.Single(this.server.Uploads).Value.Content.ToArray());
		Assert.Equal(1, this.server.UploadRequests.Count(r => r.Method == "POST"));
	}

	/// <summary>
	/// The app changes the client: its handler sees every request.
	/// </summary>
	[Fact]
	public async Task Options_ConfigureHttpHandler()
	{
		SocketsHttpHandler? given = null;
		var options = new BackgroundTransferOptions { ConfigureHttpHandler = handler => new TaggingHandler { InnerHandler = given = handler } };
		TransferCoordinator coordinator = this.Create(options);
		await coordinator.EnqueueAsync(this.Upload("u", [1, 2, 3]));
		TransferResult result = await coordinator.WatchAsync("u", TestContext.Current.CancellationToken);

		Assert.EndsWith(";tagged", File.ReadAllText(result.ResponseFilePath!));
		Assert.False(given!.UseCookies);
	}

	/// <summary>
	/// Gives a resumable upload of bytes.
	/// </summary>
	/// <param name="id">The id.</param>
	/// <param name="content">The bytes.</param>
	/// <param name="authorization">The authorization, or <see langword="null"/>.</param>
	/// <returns>The request.</returns>
	private TransferRequest ResumableUpload(string id, byte[] content, string? authorization = null)
	{
		string body = this.PathOf(id + ".body");
		File.WriteAllBytes(body, content);
		return new TransferRequest(id, TransferKind.Upload, this.server.At("files"))
		{
			BodyFilePath = body,
			Resumable = new(),
			Headers = authorization == null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Authorization"] = authorization },
		};
	}

	/// <summary>
	/// Waits until a condition holds.
	/// </summary>
	/// <param name="condition">The condition.</param>
	/// <returns>A task.</returns>
	private static async Task WaitUntilAsync(Func<Task<bool>> condition)
	{
		for (int i = 0; i < 500; i++)
		{
			if (await condition())
			{
				return;
			}

			await Task.Delay(20);
		}

		Assert.Fail("It did not happen in time.");
	}

	/// <summary>
	/// A handler of the app around the one of the library.
	/// </summary>
	private sealed class TaggingHandler : DelegatingHandler
	{
		/// <summary>
		/// Adds a header.
		/// </summary>
		/// <param name="request">The request.</param>
		/// <param name="cancellationToken">Stops it.</param>
		/// <returns>The response.</returns>
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			request.Headers.Add("X-Test", "tagged");
			return base.SendAsync(request, cancellationToken);
		}
	}

	/// <summary>
	/// Creates a coordinator over the store of the test with a platform of the test (not started).
	/// </summary>
	/// <param name="platform">The platform.</param>
	/// <returns>The coordinator.</returns>
	private TransferCoordinator CreateWith(ITransferPlatform platform)
		=> new(
			new BackgroundTransferOptions(),
			new TransferStore(Path.Combine(this.folder, "store")),
			new PathRoots(null, null),
			platform,
			() => this.authorizing ?? (ITransferHandler)this.handler,
			this.notifier,
			TimeProvider.System);

	/// <summary>
	/// Creates a coordinator over the folder of the test, with fast retries, and starts it.
	/// </summary>
	/// <param name="options">The options, or <see langword="null"/> for those of the tests.</param>
	/// <param name="time">The clock, or <see langword="null"/> for the one of the system.</param>
	/// <returns>The coordinator.</returns>
	private TransferCoordinator Create(BackgroundTransferOptions? options = null, TimeProvider? time = null)
	{
		options ??= new BackgroundTransferOptions();
		if (options.DefaultRetryPolicy.InitialDelay == new TransferRetryPolicy().InitialDelay)
		{
			options.DefaultRetryPolicy = options.DefaultRetryPolicy with { InitialDelay = TimeSpan.FromMilliseconds(100), MaxDelay = TimeSpan.FromMilliseconds(200) };
		}

		var platform = new InProcessTransferPlatform(new ManagedTransferRunner(null, options, TimeProvider.System), this.network, time ?? TimeProvider.System);
		this.platforms.Add(platform);
		var coordinator = new TransferCoordinator(
			options,
			new TransferStore(Path.Combine(this.folder, "store")),
			new PathRoots(null, null),
			platform,
			() => this.authorizing ?? (ITransferHandler)this.handler,
			this.notifier,
			TimeProvider.System);
		coordinator.EnsureStarted();
		return coordinator;
	}

	/// <summary>
	/// Gives an upload of bytes.
	/// </summary>
	/// <param name="id">The id.</param>
	/// <param name="content">The bytes.</param>
	/// <param name="path">The path of the server.</param>
	/// <returns>The request.</returns>
	private TransferRequest Upload(string id, byte[] content, string path = "echo")
	{
		string body = this.PathOf(id + ".body");
		File.WriteAllBytes(body, content);
		return new TransferRequest(id, TransferKind.Upload, this.server.At(path)) { BodyFilePath = body, Title = id };
	}

	/// <summary>
	/// Gives a download.
	/// </summary>
	/// <param name="id">The id.</param>
	/// <param name="path">The path of the server.</param>
	/// <returns>The request.</returns>
	private TransferRequest Download(string id, string path) => new(id, TransferKind.Download, this.server.At(path)) { ResponseFilePath = this.PathOf(id + ".bin") };

	/// <summary>
	/// Tells whether a record on file contains a text.
	/// </summary>
	/// <param name="text">The text.</param>
	/// <returns><see langword="true"/> when one does.</returns>
	private bool StoreContains(string text)
	{
		string store = Path.Combine(this.folder, "store");
		return Directory.Exists(store) && Directory.GetFiles(store, "*.json").Any(f =>
		{
			try
			{
				return File.ReadAllText(f).Contains(text, StringComparison.Ordinal);
			}
			catch (IOException)
			{
				return false;
			}
		});
	}

	/// <summary>
	/// Gives a path in the folder of the test.
	/// </summary>
	/// <param name="name">The name.</param>
	/// <returns>The path.</returns>
	private string PathOf(string name) => Path.Combine(this.folder, name);

	/// <summary>
	/// The clock of the system, counting its reads (each turn of the loop reads it).
	/// </summary>
	private sealed class CountingTimeProvider : TimeProvider
	{
		/// <summary>
		/// The reads.
		/// </summary>
		private long reads;

		/// <summary>
		/// Gets the times the clock was read.
		/// </summary>
		public long Reads => Interlocked.Read(ref this.reads);

		/// <summary>
		/// Gives the time, counted.
		/// </summary>
		/// <returns>The time.</returns>
		public override DateTimeOffset GetUtcNow()
		{
			Interlocked.Increment(ref this.reads);
			return base.GetUtcNow();
		}
	}

	/// <summary>
	/// The network of the tests.
	/// </summary>
	private sealed class FakeNetwork : INetworkStatus
	{
		/// <summary>
		/// Occurs when the network changes.
		/// </summary>
		public event EventHandler? Changed;

		/// <summary>
		/// Gets or sets a value indicating whether there is a network.
		/// </summary>
		public bool Available { get; set; } = true;

		/// <summary>
		/// Gets or sets a value indicating whether the network is metered only.
		/// </summary>
		public bool MeteredOnly { get; set; }

		/// <summary>
		/// Tells whether a transfer may start.
		/// </summary>
		/// <param name="allowMetered">Whether a metered network may be used.</param>
		/// <returns><see langword="true"/> when it may.</returns>
		public bool IsAvailable(bool allowMetered) => this.Available && (allowMetered || !this.MeteredOnly);

		/// <summary>
		/// Changes the network.
		/// </summary>
		/// <param name="available">Whether there is a network.</param>
		public void Set(bool available)
		{
			this.Available = available;
			this.Changed?.Invoke(this, EventArgs.Empty);
		}
	}

	/// <summary>
	/// A handler that records the results and asks for a notification.
	/// </summary>
	private sealed class RecordingHandler : ITransferHandler
	{
		/// <summary>
		/// Gets the results delivered.
		/// </summary>
		public ConcurrentQueue<TransferResult> Results { get; } = new();

		/// <summary>
		/// Gets or sets what the handler does with a result, or <see langword="null"/>.
		/// </summary>
		public Func<TransferResult, Task>? OnResult { get; set; }

		/// <summary>
		/// Records a result.
		/// </summary>
		/// <param name="result">The result.</param>
		/// <param name="cancellationToken">Not used.</param>
		/// <returns>A notification.</returns>
		public async Task<TransferNotification?> OnFinishedAsync(TransferResult result, CancellationToken cancellationToken)
		{
			this.Results.Enqueue(result);
			if (this.OnResult != null)
			{
				await this.OnResult(result);
			}

			return new TransferNotification(result.State.ToString(), result.Id);
		}
	}

	/// <summary>
	/// A handler that also renews the authorizations.
	/// </summary>
	/// <param name="renew">Gives the headers, or <see langword="null"/> to give up.</param>
	private sealed class AuthorizingHandler(Func<TransferUnauthorized, IReadOnlyDictionary<string, string>?> renew) : ITransferHandler, ITransferAuthorizer
	{
		/// <summary>
		/// Gets the transfers refused, in the order they were asked.
		/// </summary>
		public ConcurrentQueue<TransferUnauthorized> Asked { get; } = new();

		/// <summary>
		/// Gets what to wait for before answering, or <see langword="null"/>.
		/// </summary>
		public Func<Task>? Wait { get; init; }

		/// <summary>
		/// Does nothing with an outcome.
		/// </summary>
		/// <param name="result">The result.</param>
		/// <param name="cancellationToken">Not used.</param>
		/// <returns>No notification.</returns>
		public Task<TransferNotification?> OnFinishedAsync(TransferResult result, CancellationToken cancellationToken) => Task.FromResult<TransferNotification?>(null);

		/// <summary>
		/// Records the request and gives the headers.
		/// </summary>
		/// <param name="unauthorized">The transfer refused.</param>
		/// <param name="cancellationToken">Not used.</param>
		/// <returns>The headers.</returns>
		public async Task<IReadOnlyDictionary<string, string>?> RenewAuthorizationAsync(TransferUnauthorized unauthorized, CancellationToken cancellationToken)
		{
			this.Asked.Enqueue(unauthorized);
			if (this.Wait != null)
			{
				await this.Wait();
			}

			return renew(unauthorized);
		}
	}

	/// <summary>
	/// A notifier that records the notifications.
	/// </summary>
	private sealed class RecordingNotifier : ITransferNotifier
	{
		/// <summary>
		/// Gets the notifications shown.
		/// </summary>
		public ConcurrentQueue<(string Id, TransferNotification Notification)> Shown { get; } = new();

		/// <summary>
		/// Records a notification.
		/// </summary>
		/// <param name="id">The id of the transfer.</param>
		/// <param name="notification">The notification.</param>
		public void Show(string id, TransferNotification notification) => this.Shown.Enqueue((id, notification));
	}

	/// <summary>
	/// A platform that only counts the signals.
	/// </summary>
	private sealed class CountingPlatform : ITransferPlatform
	{
		/// <summary>
		/// Gets the signals received.
		/// </summary>
		public int Kicks { get; private set; }

		/// <summary>
		/// Gets a value indicating whether attempts die with the process.
		/// </summary>
		public bool AttemptsDieWithProcess => true;

		/// <summary>
		/// Starts nothing.
		/// </summary>
		/// <param name="coordinator">The coordinator.</param>
		public void Start(TransferCoordinator coordinator)
		{
		}

		/// <summary>
		/// Counts a signal.
		/// </summary>
		/// <param name="atStart">Not used.</param>
		public void Kick(bool atStart = false) => this.Kicks++;

		/// <summary>
		/// Stops nothing.
		/// </summary>
		/// <param name="id">The id.</param>
		/// <param name="keepPartial">Whether to keep the partial file.</param>
		/// <returns>A task.</returns>
		public Task StopAttemptAsync(string id, bool keepPartial) => Task.CompletedTask;
	}
}
