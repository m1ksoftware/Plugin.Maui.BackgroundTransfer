// --------------------------------------------------------------------------------------------------------------------
// File:        RegressionTests.cs
// Project:     Plugin.Maui.BackgroundTransfer.Tests
// Created:     2026-12-26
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
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Plugin.Maui.BackgroundTransfer.Core;

namespace Plugin.Maui.BackgroundTransfer.Tests;

/// <summary>
/// Tests of defects that must not come back, each with the sequence that showed it.
/// </summary>
public sealed class RegressionTests : IAsyncLifetime
{
	/// <summary>
	/// The folder of the files of a test.
	/// </summary>
	private readonly string folder = Path.Combine(Path.GetTempPath(), $"bt-regr-{Guid.NewGuid():N}");

	/// <summary>
	/// The platforms started, stopped at the end.
	/// </summary>
	private readonly List<InProcessTransferPlatform> platforms = [];

	/// <summary>
	/// The coordinators created: their deliveries end before the files are deleted.
	/// </summary>
	private readonly List<TransferCoordinator> coordinators = [];

	/// <summary>
	/// The server.
	/// </summary>
	private TestServer server = null!;

	/// <summary>
	/// Gives the handler of the app.
	/// </summary>
	private Func<ITransferHandler?> resolve = () => null;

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

		foreach (TransferCoordinator coordinator in this.coordinators)
		{
			await coordinator.WaitForDeliveriesAsync(TimeSpan.FromSeconds(5));
		}

		await this.server.DisposeAsync();
		Directory.Delete(this.folder, true);
	}

	/// <summary>
	/// A server that refuses a large upload with 401 without reading it, on a slow uplink: the 401 is seen (not a
	/// connection lost while sending) and the authorization is renewed.
	/// </summary>
	[Fact]
	public async Task Upload_RefusedEarly_AuthorizationRenewed()
	{
		long stored = 0;
		await using WebApplication web = await StartWebAsync(app => app.MapPost("/up", async (HttpContext context) =>
		{
			if (context.Request.Headers.Authorization != "Bearer new")
			{
				return Results.Text("expired", statusCode: 401);
			}

			byte[] buffer = new byte[81920];
			int read;
			while ((read = await context.Request.Body.ReadAsync(buffer)) > 0)
			{
				stored += read;
			}

			return Results.Ok();
		}));
		var app = new FuncHandler(_ => Task.CompletedTask);
		this.resolve = () => app;
		TransferCoordinator manager = this.Create(new BackgroundTransferOptions { ConfigureHttpHandler = handler => Throttle(handler, () => app.Renewals == 0) });

		await manager.EnqueueAsync(this.Upload("u", 12_000_000, new Uri(web.Urls.First() + "/up"), new() { ["Authorization"] = "Bearer old" }));

		TransferResult result = await manager.WatchAsync("u", Timeout());
		Assert.Equal((TransferState.Completed, 1, 1, 12_000_000), (result.State, result.Attempts, app.Renewals, stored));
	}

	/// <summary>
	/// A server (or an old proxy) that refuses the header <c>Expect</c> gets the upload without it.
	/// </summary>
	[Fact]
	public async Task Upload_ExpectRefused_SentWithoutIt()
	{
		await using WebApplication web = await StartWebAsync(app => app.MapPost("/up", async (HttpContext context) =>
		{
			if (context.Request.Headers.Expect.Count > 0)
			{
				return Results.StatusCode(417);
			}

			await context.Request.Body.CopyToAsync(Stream.Null);
			return Results.Ok();
		}));
		TransferCoordinator manager = this.Create();

		await manager.EnqueueAsync(this.Upload("u", 5_000_000, new Uri(web.Urls.First() + "/up")));

		TransferResult result = await manager.WatchAsync("u", Timeout());
		Assert.Equal((TransferState.Completed, 1), (result.State, result.Attempts));
	}

	/// <summary>
	/// An id forgotten and used again while the outcome of the first transfer is still being handled: who watches the new
	/// one gets its outcome, not the one before.
	/// </summary>
	[Fact]
	public async Task SameId_WatcherGetsTheNewOutcome()
	{
		this.resolve = () => new FuncHandler(r => Task.Delay(r.State == TransferState.Cancelled ? 500 : 0));
		TransferCoordinator manager = this.Create();
		await manager.EnqueueAsync(this.Download("x", this.server.At("slow-file")));
		await Task.Delay(200, TestContext.Current.CancellationToken);

		await manager.ForgetAsync("x");
		await manager.EnqueueAsync(this.Download("x", this.server.At("slow-file")));

		Assert.Equal(TransferState.Completed, (await manager.WatchAsync("x", Timeout())).State);
	}

	/// <summary>
	/// A handler that forgets its transfer, enqueues the same id and is still busy when the new one ends: the new outcome
	/// is delivered too.
	/// </summary>
	[Fact]
	public async Task SameId_NewOutcomeDelivered()
	{
		TransferCoordinator manager = null!;
		var seen = new ConcurrentQueue<TransferState>();
		this.resolve = () => new FuncHandler(async result =>
		{
			seen.Enqueue(result.State);
			if (seen.Count == 1)
			{
				await manager.ForgetAsync("x");
				await manager.EnqueueAsync(this.Upload("x", 10, this.server.At("echo")));
				await Task.Delay(700);
			}
		});
		manager = this.Create();

		await manager.EnqueueAsync(this.Upload("x", 10, this.server.At("fault")));

		await WaitUntil(() => seen.Count == 2);
		Assert.Equal([TransferState.Failed, TransferState.Completed], seen);
	}

	/// <summary>
	/// A transfer forgotten while its delivery is put off (the handler failed), or by the handler that then fails: who
	/// watches it does not wait forever.
	/// </summary>
	/// <param name="inHandler">Whether the handler forgets it.</param>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Forget_ReleasesTheWatchers(bool inHandler)
	{
		TransferCoordinator manager = null!;
		var called = new TaskCompletionSource();
		this.resolve = () => new FuncHandler(async _ =>
		{
			await Task.Delay(200);
			if (inHandler)
			{
				await manager.ForgetAsync("x");
			}

			called.TrySetResult();
			throw new InvalidOperationException("The storage is not ready");
		});
		manager = this.Create();
		await manager.EnqueueAsync(this.Upload("x", 10, this.server.At("echo")));
		Task<TransferResult> watching = manager.WatchAsync("x", Timeout());
		await called.Task.WaitAsync(Timeout());
		await Task.Delay(200, TestContext.Current.CancellationToken);

		await manager.ForgetAsync("x");

		Assert.Equal(TransferState.Completed, (await watching).State);
	}

	/// <summary>
	/// A handler that cannot be created (its services throw), or that never ends, is tried again as one that throws.
	/// </summary>
	/// <param name="hangs">Whether it never ends, instead of failing to be created.</param>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Delivery_HandlerNotCreatedOrStuck_TriedAgain(bool hangs)
	{
		int calls = 0;
		this.resolve = () => ++calls > 1 ? new FuncHandler(_ => Task.CompletedTask)
			: hangs ? new FuncHandler(_ => new TaskCompletionSource().Task) : throw new InvalidOperationException("The services failed");
		TransferCoordinator manager = this.Create();
		manager.DeliveryRetryDelay = TimeSpan.FromMilliseconds(200);
		manager.HandlerTimeout = TimeSpan.FromMilliseconds(300);

		await manager.EnqueueAsync(this.Upload("x", 10, this.server.At("echo")));

		Assert.Equal(TransferState.Completed, (await manager.WatchAsync("x", Timeout())).State);
		Assert.Equal(2, calls);
	}

	/// <summary>
	/// A transfer stopped by the system after the time of its retries starts again: the stops are not failures.
	/// </summary>
	[Fact]
	public async Task SystemStop_AfterTheTimeOfTheRetries_StartsAgain()
	{
		var options = new BackgroundTransferOptions { DefaultRetryPolicy = new() { MaxRetryDuration = TimeSpan.FromMilliseconds(300) } };
		TransferCoordinator manager = this.Create(options);
		await manager.EnqueueAsync(this.Download("x", this.server.At("slow-file")));
		await Task.Delay(700, TestContext.Current.CancellationToken);

		await this.platforms[0].DisposeAsync();
		this.platforms.Clear();

		Assert.Equal(TransferState.Retrying, (await manager.GetAsync("x"))!.State);
	}

	/// <summary>
	/// A server that gives fewer bytes than the range asked: the rest is asked, the file is whole.
	/// </summary>
	[Fact]
	public async Task Download_ShortRange_GoesOn()
	{
		using var raw = new RawServer(
			Answer("HTTP/1.1 200 OK\nContent-Length: 10\nETag: \"a\"\nConnection: close", "01234"),
			Answer("HTTP/1.1 206 Partial Content\nContent-Length: 2\nContent-Range: bytes 5-6/10\nETag: \"a\"\nConnection: close", "56"),
			Answer("HTTP/1.1 206 Partial Content\nContent-Length: 3\nContent-Range: bytes 7-9/10\nETag: \"a\"\nConnection: close", "789"));
		TransferCoordinator manager = this.Create();

		await manager.EnqueueAsync(this.Download("x", raw.Address));

		TransferResult result = await manager.WatchAsync("x", Timeout());
		Assert.Equal((TransferState.Completed, 2), (result.State, result.Attempts));
		Assert.Equal("0123456789", File.ReadAllText(this.PathOf("x.bin")));
	}

	/// <summary>
	/// A download with a <c>Range</c> of the app starts again after a cut: a range of the library would join other bytes.
	/// </summary>
	[Fact]
	public async Task Download_RangeOfTheApp_NotResumed()
	{
		using var raw = new RawServer(
			Answer("HTTP/1.1 206 Partial Content\nContent-Length: 10\nContent-Range: bytes 10-19/20\nETag: \"a\"\nConnection: close", "ABCDE"),
			Answer("HTTP/1.1 206 Partial Content\nContent-Length: 10\nContent-Range: bytes 10-19/20\nETag: \"a\"\nConnection: close", "ABCDEFGHIJ"));
		TransferCoordinator manager = this.Create();

		await manager.EnqueueAsync(this.Download("x", raw.Address, new() { ["range"] = "bytes=10-19" }));

		Assert.Equal(TransferState.Completed, (await manager.WatchAsync("x", Timeout())).State);
		Assert.Equal("ABCDEFGHIJ", File.ReadAllText(this.PathOf("x.bin")));
		Assert.All(raw.Requests, r => Assert.Contains("bytes=10-19", r));
	}

	/// <summary>
	/// Headers and types that would write other headers in the request, or be dropped, are refused when enqueued.
	/// </summary>
	/// <param name="name">The name of a header.</param>
	/// <param name="value">Its value.</param>
	/// <param name="type">The type of the body.</param>
	[Theory]
	[InlineData("X-Token", "abc\r\nX-Injected: 1", null)]
	[InlineData("X-Token", "abc\n", null)]
	[InlineData("X-Token", "abc\0", null)]
	[InlineData("Bad Name", "v", null)]
	[InlineData("", "v", null)]
	[InlineData("X-Token", "abc", "text/plain\r\nX-Injected: 1")]
	public async Task Headers_NotValid_Refused(string name, string value, string? type)
		=> await Assert.ThrowsAsync<ArgumentException>(() => this.Create().EnqueueAsync(this.Upload("x", 1, this.server.At("echo"), new() { [name] = value }, type)));

	/// <summary>
	/// The type given both as a header and as <see cref="TransferRequest.ContentType"/> is sent once.
	/// </summary>
	[Fact]
	public async Task ContentType_GivenTwice_SentOnce()
	{
		using var raw = new RawServer(Answer("HTTP/1.1 200 OK\nContent-Length: 0\nConnection: close", string.Empty));
		TransferCoordinator manager = this.Create();

		await manager.EnqueueAsync(this.Upload("x", 3, raw.Address, new() { ["content-type"] = "text/plain" }, "image/jpeg"));

		await manager.WatchAsync("x", Timeout());
		Assert.Contains("Content-Type: image/jpeg\r\n", Assert.Single(raw.Requests));
	}

	/// <summary>
	/// Headers renewed by the app that are not valid count as a renewal that failed: they are not sent.
	/// </summary>
	[Fact]
	public async Task Authorization_HeadersNotValid_NotSent()
	{
		var app = new FuncHandler(_ => Task.CompletedTask) { Token = "Bearer new\n" };
		this.resolve = () => app;
		TransferCoordinator manager = this.Create(new BackgroundTransferOptions { DefaultRetryPolicy = new() { MaxAttempts = 2 } });

		await manager.EnqueueAsync(this.Upload("x", 3, this.server.At("secure-echo"), new() { ["Authorization"] = "Bearer old" }));

		TransferResult result = await manager.WatchAsync("x", Timeout());
		Assert.Equal((TransferState.Failed, 401), (result.State, result.StatusCode));
		Assert.Equal("Bearer old", result.Request.Headers["Authorization"]);
	}

	/// <summary>
	/// A failure tells the status and the response of its own attempt, not those of one before.
	/// </summary>
	[Fact]
	public async Task Failure_WithoutTheStatusOfAnotherAttempt()
	{
		using var raw = new RawServer(Answer("HTTP/1.1 503 Busy\nContent-Length: 4\nConnection: close", "busy"), []);
		TransferCoordinator manager = this.Create(new BackgroundTransferOptions { DefaultRetryPolicy = new() { MaxAttempts = 2 } });

		await manager.EnqueueAsync(this.Download("x", raw.Address));

		TransferResult result = await manager.WatchAsync("x", Timeout());
		Assert.Equal((TransferErrorKind.ConnectionLost, null, null), (result.Error?.Kind, result.StatusCode, result.ResponseFilePath));
	}

	/// <summary>
	/// A transfer forgotten while the body of an error arrives leaves no file.
	/// </summary>
	[Fact]
	public async Task Forget_WhileReceivingAnError_LeavesNoFile()
	{
		using var raw = new RawServer(Answer("HTTP/1.1 500 Error\nContent-Length: 10", "abc")) { Hold = TimeSpan.FromSeconds(10) };
		TransferCoordinator manager = this.Create();
		await manager.EnqueueAsync(this.Download("x", raw.Address));
		await WaitUntil(() => Directory.GetFiles(this.folder, "x.bin*").Length > 0);

		await manager.ForgetAsync("x");

		Assert.Empty(Directory.GetFiles(this.folder, "x.bin*"));
	}

	/// <summary>
	/// A server that tells different bytes at each question (e.g. more servers not in step) does not keep an attempt
	/// going without end.
	/// </summary>
	[Fact]
	public void Resumable_OffsetsThatAlternate_End()
	{
		File.WriteAllBytes(this.PathOf("t"), new byte[10]);
		var request = new TransferRequest("t", TransferKind.Upload, new Uri("http://localhost/files")) { BodyFilePath = this.PathOf("t"), Resumable = new() };
		var session = new ResumableSession(request, new UploadPoint(new Uri("http://localhost/files/1"), false), _ => { });
		TransferError? error = null;
		int requests = 0;
		while (error == null && requests < 100)
		{
			string offset = requests++ % 4 == 0 ? "5" : "3";
			error = session.Step == ResumableStep.Locate ? session.Answer(200, name => name == ResumableSession.OffsetHeader ? offset : null) : session.Answer(409, _ => null);
		}

		Assert.InRange(requests, 1, 20);
		Assert.Equal(409, error?.StatusCode);
	}

	/// <summary>
	/// A turn of the loop does not build again what the transfers in the queue always have (requests, names of files).
	/// </summary>
	[Fact]
	public async Task Queue_Long_CheapToRead()
	{
		TransferCoordinator manager = this.Create(new BackgroundTransferOptions { MaxConcurrentTransfers = 1 });
		await manager.EnqueueAsync(this.Download("hold", this.server.At("slow-file")));
		for (int i = 0; i < 100; i++)
		{
			await manager.EnqueueAsync(this.Upload($"t{i}", 1, this.server.At("echo")));
		}

		manager.GetPending();
		long before = GC.GetAllocatedBytesForCurrentThread();
		Assert.Equal(101, manager.GetPending().Count);

		Assert.InRange((GC.GetAllocatedBytesForCurrentThread() - before) / 101, 0, 400);
	}

	/// <summary>
	/// A transfer that moves for longer than the time of its retries does not end when the network drops for a moment, nor
	/// does one in the queue of the system at the second drop; a wait as long as that time ends it (iOS).
	/// </summary>
	[Fact]
	public async Task NetworkDrop_AfterTheTimeOfTheRetries_NotExpired()
	{
		var time = new ManualTime();
		var platform = new StillPlatform(false);
		TransferCoordinator manager = this.Create(platform, time);
		await manager.EnqueueAsync(this.Upload("moving", 10, this.server.At("echo")));
		await manager.EnqueueAsync(this.Upload("queued", 10, this.server.At("echo")));
		manager.TryBeginAttempt("moving", false);
		manager.TryBeginAttempt("queued", false);
		manager.ReportProgress("moving", 1, 10);
		void Drop(TimeSpan duration)
		{
			manager.SetWaitingForNetwork("moving");
			manager.SetWaitingForNetwork("queued");
			time.Now += duration;
			manager.ExpireWaiting();
		}

		for (int i = 0; i < 2; i++)
		{
			time.Now += TimeSpan.FromHours(2);
			Drop(TimeSpan.FromMinutes(1));
			Assert.Equal([TransferState.WaitingForNetwork, TransferState.WaitingForNetwork], (await manager.GetAllAsync()).Select(t => t.State));
			manager.ClearWaitingForNetwork("moving");
			manager.ClearWaitingForNetwork("queued");
		}

		// The one that never moved has all the time of its retries, still
		manager.ReportProgress("queued", 1, 10);
		time.Now += TimeSpan.FromMinutes(30);
		manager.CompleteAttempt("queued", new(null, null, new TransferError(TransferErrorKind.ConnectionLost, "cut")));
		Assert.Equal(TransferState.Retrying, (await manager.GetAsync("queued"))!.State);

		Drop(TimeSpan.FromMinutes(61));
		Assert.All(await manager.GetAllAsync(), t => Assert.Equal((TransferState.Failed, TransferErrorKind.Expired), (t.State, t.Error!.Kind)));
	}

	/// <summary>
	/// The attempts the system does not know anymore: the one sent whole that cannot be repeated fails, the others start
	/// again (iOS).
	/// </summary>
	[Fact]
	public async Task Attempts_LostByTheSystem_SentOnesNotRepeated()
	{
		TransferCoordinator manager = this.Create(new StillPlatform(false), TimeProvider.System);
		foreach (string id in new[] { "sent", "half", "waiting" })
		{
			await manager.EnqueueAsync(this.Upload(id, 10, this.server.At("echo")));
			manager.TryBeginAttempt(id, false);
		}

		manager.ReportProgress("sent", 10, 10);
		manager.MarkRequestSent("sent");
		manager.ReportProgress("half", 5, 10);

		manager.RecoverLost(["sent", "half", "waiting"]);

		TransferInfo sent = (await manager.GetAsync("sent"))!;
		Assert.Equal((TransferState.Failed, TransferErrorKind.Interrupted, true), (sent.State, sent.Error!.Kind, sent.Error.RequestFullySent));
		Assert.Equal((TransferState.Queued, 0), ((await manager.GetAsync("half"))!.State, (await manager.GetAsync("half"))!.Attempt));
		Assert.Equal(TransferState.Queued, (await manager.GetAsync("waiting"))!.State);
	}

	/// <summary>
	/// Records that cannot be read at the start (the device locked) are told, and read later.
	/// </summary>
	[Fact]
	public async Task Records_NotReadableAtStart_ReadLater()
	{
		Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix permissions");
#pragma warning disable CA1416 // Not on Windows: see above
		TransferCoordinator before = this.Create(new StillPlatform(false), TimeProvider.System);
		await before.EnqueueAsync(this.Upload("x", 10, this.server.At("echo")));
		string record = Assert.Single(Directory.GetFiles(this.PathOf("store"), "*.json"));
		UnixFileMode mode = File.GetUnixFileMode(record);
		File.SetUnixFileMode(record, UnixFileMode.None);
		TransferCoordinator manager = this.Create(new StillPlatform(false), TimeProvider.System);
		Assert.True(manager.HasUnreadRecords);
		Assert.Empty(await manager.GetAllAsync());

		File.SetUnixFileMode(record, mode);
#pragma warning restore CA1416
		manager.LoadMissing();

		Assert.False(manager.HasUnreadRecords);
		Assert.Equal("x", Assert.Single(await manager.GetAllAsync()).Id);
	}

	/// <summary>
	/// A pause left to the system (iOS) is still told to the app, with the error before it, until the bytes move.
	/// </summary>
	[Fact]
	public async Task Pause_LeftToTheSystem_Told()
	{
		var time = new ManualTime();
		TransferCoordinator manager = this.Create(new StillPlatform(false), time);
		await manager.EnqueueAsync(this.Download("x", this.server.At("file")));
		manager.TryBeginAttempt("x", false);
		manager.CompleteAttempt("x", new(null, null, new TransferError(TransferErrorKind.ConnectionLost, "cut")));
		DateTimeOffset? next = (await manager.GetAsync("x"))!.NextAttemptAt;
		Assert.NotNull(next);

		manager.TryBeginAttempt("x", false, true, next);

		TransferInfo paused = (await manager.GetAsync("x"))!;
		Assert.Equal((TransferState.Retrying, next, TransferErrorKind.ConnectionLost), (paused.State, paused.NextAttemptAt, paused.Error?.Kind));
		manager.ReportProgress("x", 1, 10);
		TransferInfo moving = (await manager.GetAsync("x"))!;
		Assert.Equal((TransferState.Running, null, null), (moving.State, moving.NextAttemptAt, moving.Error));
	}

	/// <summary>
	/// A download that the system ended while the app was closed (iOS) counts all its bytes, not those seen by the app.
	/// </summary>
	[Fact]
	public async Task Download_EndedWithTheAppClosed_CountsEveryByte()
	{
		TransferCoordinator manager = this.Create(new StillPlatform(false), new ManualTime());
		await manager.EnqueueAsync(this.Download("x", this.server.At("file")));
		manager.TryBeginAttempt("x", false);
		manager.ReportProgress("x", 40, 100);
		string file = (await manager.GetAsync("x"))!.Request.ResponseFilePath ?? this.PathOf("x.answer");
		await File.WriteAllBytesAsync(file, new byte[100], TestContext.Current.CancellationToken);

		manager.CompleteAttempt("x", new(200, file, null));

		TransferProgress progress = (await manager.GetAsync("x"))!.Progress;
		Assert.Equal((100, 100, 1), (progress.BytesTransferred, progress.TotalBytes, progress.Fraction));
	}

	/// <summary>
	/// What the library writes for a transfer goes when it ends without an attempt too, and the data to resume it are not
	/// next to the file of the app.
	/// </summary>
	[Fact]
	public async Task Expired_LeavesNoCopy()
	{
		var time = new ManualTime();
		TransferCoordinator manager = this.Create(new StillPlatform(false), time);
		await manager.EnqueueAsync(this.Download("x", this.server.At("file")));
		TransferFiles files = manager.FilesFor("x")!;
		Assert.StartsWith(this.PathOf("store"), files.Resume);
		Directory.CreateDirectory(Path.GetDirectoryName(files.Work)!);
		File.WriteAllText(files.Work, "copy");
		manager.SetWaitingForNetwork("x");
		time.Now += TimeSpan.FromHours(2);

		manager.ExpireWaiting();

		Assert.False(File.Exists(files.Work));
	}

	/// <summary>
	/// The files anywhere in the container of an iOS app (<c>Documents</c>, <c>tmp</c>) are found after an update moved it.
	/// </summary>
	/// <param name="path">A file in the container before.</param>
	/// <param name="stored">How it is saved.</param>
	/// <param name="after">The file in the container after.</param>
	[Theory]
	[InlineData("/var/app/1/Documents/a.jpg", "{home}/Documents/a.jpg", "/var/app/2/Documents/a.jpg")]
	[InlineData("/private/var/app/1/tmp/a.jpg", "{home}/tmp/a.jpg", "/var/app/2/tmp/a.jpg")]
	[InlineData("/var/app/1/Library/a.jpg", "{appdata}/a.jpg", "/var/app/2/Library/a.jpg")]
	[InlineData("/var/app/10/a.jpg", "/var/app/10/a.jpg", "/var/app/10/a.jpg")]
	public void Paths_InTheContainer_FollowIt(string path, string stored, string after)
	{
		Assert.SkipWhen(OperatingSystem.IsWindows(), "Paths of iOS");
		static PathRoots Of(string home) => new(home + "/Library", home + "/Library/Caches", null, home);

		Assert.Equal(stored, Of("/var/app/1").ToStored(path));
		Assert.Equal(after, Of("/var/app/2").FromStored(stored));
	}

	/// <summary>
	/// Gives an answer in bytes.
	/// </summary>
	/// <param name="head">The status and the headers.</param>
	/// <param name="body">The body.</param>
	/// <returns>The bytes.</returns>
	private static byte[] Answer(string head, string body) => Encoding.Latin1.GetBytes(head.Replace("\n", "\r\n") + "\r\n\r\n" + body);

	/// <summary>
	/// Gives a token that ends a wait too long.
	/// </summary>
	/// <returns>The token.</returns>
	private static CancellationToken Timeout() => new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token;

	/// <summary>
	/// Waits until a condition holds.
	/// </summary>
	/// <param name="condition">The condition.</param>
	/// <returns>A task.</returns>
	private static async Task WaitUntil(Func<bool> condition)
	{
		CancellationToken timeout = Timeout();
		while (!condition())
		{
			await Task.Delay(20, timeout);
		}
	}

	/// <summary>
	/// Starts a server with its own paths.
	/// </summary>
	/// <param name="map">Maps the paths.</param>
	/// <returns>The server.</returns>
	private static async Task<WebApplication> StartWebAsync(Action<WebApplication> map)
	{
		WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
		builder.WebHost.UseUrls("http://127.0.0.1:0");
		WebApplication web = builder.Build();
		map(web);
		await web.StartAsync();
		return web;
	}

	/// <summary>
	/// Makes the uplink slow (1.5 MB/s), with a small buffer of the socket.
	/// </summary>
	/// <param name="handler">The handler of the library.</param>
	/// <param name="slow">Whether it is slow now.</param>
	/// <returns>The handler.</returns>
	private static HttpMessageHandler Throttle(SocketsHttpHandler handler, Func<bool> slow)
	{
		// The answer decides, not how busy the machine of the tests is
		handler.Expect100ContinueTimeout = TimeSpan.FromSeconds(15);
		handler.ConnectCallback = async (context, token) =>
		{
			var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, SendBufferSize = 65536 };
			await socket.ConnectAsync(context.DnsEndPoint, token);
			return new SlowStream(socket, slow);
		};
		return handler;
	}

	/// <summary>
	/// Creates a manager with short pauses between the attempts.
	/// </summary>
	/// <param name="options">The options, or <see langword="null"/>.</param>
	/// <returns>The manager.</returns>
	private TransferCoordinator Create(BackgroundTransferOptions? options = null)
	{
		options ??= new BackgroundTransferOptions();
		options.DefaultRetryPolicy = options.DefaultRetryPolicy with { InitialDelay = TimeSpan.FromMilliseconds(100), MaxDelay = TimeSpan.FromMilliseconds(200) };
		var platform = new InProcessTransferPlatform(new ManagedTransferRunner(null, options, TimeProvider.System), new AlwaysOn(), TimeProvider.System);
		this.platforms.Add(platform);
		var manager = new TransferCoordinator(options, new TransferStore(this.PathOf("store")), new PathRoots(null, null), platform, () => this.resolve(), new NullTransferNotifier(), TimeProvider.System);
		this.coordinators.Add(manager);
		manager.EnsureStarted();
		return manager;
	}

	/// <summary>
	/// Creates a manager with a platform driven by the test.
	/// </summary>
	/// <param name="platform">The platform.</param>
	/// <param name="time">The clock.</param>
	/// <returns>The manager.</returns>
	private TransferCoordinator Create(ITransferPlatform platform, TimeProvider time)
	{
		var manager = new TransferCoordinator(new BackgroundTransferOptions(), new TransferStore(this.PathOf("store")), new PathRoots(null, null), platform, () => null, new NullTransferNotifier(), time);
		this.coordinators.Add(manager);
		manager.EnsureStarted();
		return manager;
	}

	/// <summary>
	/// Gives a file of the test.
	/// </summary>
	/// <param name="name">The name.</param>
	/// <returns>The path.</returns>
	private string PathOf(string name) => Path.Combine(this.folder, name);

	/// <summary>
	/// Gives an upload.
	/// </summary>
	/// <param name="id">The id.</param>
	/// <param name="size">The bytes of its file.</param>
	/// <param name="address">The address.</param>
	/// <param name="headers">The headers, or <see langword="null"/>.</param>
	/// <param name="type">The type of the body, or <see langword="null"/>.</param>
	/// <returns>The request.</returns>
	private TransferRequest Upload(string id, int size, Uri address, Dictionary<string, string>? headers = null, string? type = null)
	{
		File.WriteAllBytes(this.PathOf(id + ".body"), new byte[size]);
		return new(id, TransferKind.Upload, address) { BodyFilePath = this.PathOf(id + ".body"), Headers = headers ?? [], ContentType = type };
	}

	/// <summary>
	/// Gives a download.
	/// </summary>
	/// <param name="id">The id.</param>
	/// <param name="address">The address.</param>
	/// <param name="headers">The headers, or <see langword="null"/>.</param>
	/// <returns>The request.</returns>
	private TransferRequest Download(string id, Uri address, Dictionary<string, string>? headers = null)
		=> new(id, TransferKind.Download, address) { ResponseFilePath = this.PathOf(id + ".bin"), Headers = headers ?? [] };

	/// <summary>
	/// A clock moved by the test.
	/// </summary>
	private sealed class ManualTime : TimeProvider
	{
		/// <summary>
		/// Gets or sets the time.
		/// </summary>
		public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

		/// <summary>
		/// Gives the time.
		/// </summary>
		/// <returns>The time.</returns>
		public override DateTimeOffset GetUtcNow() => this.Now;
	}

	/// <summary>
	/// A platform that moves nothing: the test tells what happens.
	/// </summary>
	/// <param name="dies">Whether the attempts die with the process.</param>
	private sealed class StillPlatform(bool dies) : ITransferPlatform
	{
		/// <summary>
		/// Gets a value indicating whether the attempts die with the process.
		/// </summary>
		public bool AttemptsDieWithProcess => dies;

		/// <summary>
		/// Does nothing.
		/// </summary>
		/// <param name="coordinator">Not used.</param>
		public void Start(TransferCoordinator coordinator)
		{
		}

		/// <summary>
		/// Does nothing.
		/// </summary>
		/// <param name="atStart">Not used.</param>
		public void Kick(bool atStart = false)
		{
		}

		/// <summary>
		/// Does nothing.
		/// </summary>
		/// <param name="id">Not used.</param>
		/// <param name="keepPartial">Not used.</param>
		/// <returns>A task.</returns>
		public Task StopAttemptAsync(string id, bool keepPartial) => Task.CompletedTask;
	}

	/// <summary>
	/// A network always there.
	/// </summary>
	private sealed class AlwaysOn : INetworkStatus
	{
		/// <summary>
		/// Never raised.
		/// </summary>
		public event EventHandler? Changed
		{
			add { }
			remove { }
		}

		/// <summary>
		/// Tells there is a network.
		/// </summary>
		/// <param name="allowMetered">Not used.</param>
		/// <returns><see langword="true"/>.</returns>
		public bool IsAvailable(bool allowMetered) => true;
	}

	/// <summary>
	/// A handler of the app made of a function.
	/// </summary>
	/// <param name="finished">What to do with an outcome.</param>
	private sealed class FuncHandler(Func<TransferResult, Task> finished) : ITransferHandler, ITransferAuthorizer
	{
		/// <summary>
		/// The renewals asked.
		/// </summary>
		private int renewals;

		/// <summary>
		/// Gets the renewals asked.
		/// </summary>
		public int Renewals => Volatile.Read(ref this.renewals);

		/// <summary>
		/// Gets the authorization given.
		/// </summary>
		public string Token { get; init; } = "Bearer new";

		/// <summary>
		/// Handles an outcome.
		/// </summary>
		/// <param name="result">The result.</param>
		/// <param name="cancellationToken">Not used.</param>
		/// <returns>No notification.</returns>
		public async Task<TransferNotification?> OnFinishedAsync(TransferResult result, CancellationToken cancellationToken)
		{
			await finished(result);
			return null;
		}

		/// <summary>
		/// Gives a new authorization.
		/// </summary>
		/// <param name="unauthorized">Not used.</param>
		/// <param name="cancellationToken">Not used.</param>
		/// <returns>The headers.</returns>
		public Task<IReadOnlyDictionary<string, string>?> RenewAuthorizationAsync(TransferUnauthorized unauthorized, CancellationToken cancellationToken)
		{
			Interlocked.Increment(ref this.renewals);
			return Task.FromResult<IReadOnlyDictionary<string, string>?>(new Dictionary<string, string> { ["Authorization"] = this.Token });
		}
	}

	/// <summary>
	/// A server that gives an answer written by hand to each connection (the last one again when they end), then closes it.
	/// </summary>
	private sealed class RawServer : IDisposable
	{
		/// <summary>
		/// The listener.
		/// </summary>
		private readonly TcpListener listener = new(IPAddress.Loopback, 0);

		/// <summary>
		/// Initializes a new instance of the <see cref="RawServer"/> class.
		/// </summary>
		/// <param name="answers">The answers.</param>
		public RawServer(params byte[][] answers)
		{
			this.listener.Start();
			_ = this.ServeAsync(answers);
		}

		/// <summary>
		/// Gets the address.
		/// </summary>
		public Uri Address => new($"http://127.0.0.1:{((IPEndPoint)this.listener.LocalEndpoint).Port}/f");

		/// <summary>
		/// Gets how long a connection stays open after its answer.
		/// </summary>
		public TimeSpan Hold { get; init; } = TimeSpan.FromMilliseconds(100);

		/// <summary>
		/// Gets the requests received, without their body.
		/// </summary>
		public ConcurrentQueue<string> Requests { get; } = new();

		/// <summary>
		/// Stops the server.
		/// </summary>
		public void Dispose() => this.listener.Dispose();

		/// <summary>
		/// Answers the connections.
		/// </summary>
		/// <param name="answers">The answers.</param>
		/// <returns>A task.</returns>
		private async Task ServeAsync(byte[][] answers)
		{
			try
			{
				for (int i = 0; ; i++)
				{
					using TcpClient client = await this.listener.AcceptTcpClientAsync();
					NetworkStream stream = client.GetStream();
					var text = new StringBuilder();
					byte[] buffer = new byte[8192];
					int read;
					while (!text.ToString().Contains("\r\n\r\n") && (read = await stream.ReadAsync(buffer)) > 0)
					{
						text.Append(Encoding.Latin1.GetString(buffer, 0, read));
					}

					this.Requests.Enqueue(text.ToString());
					await stream.WriteAsync(answers[Math.Min(i, answers.Length - 1)]);
					await Task.Delay(this.Hold);
				}
			}
			catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
			{
				// Stopped
			}
		}
	}

	/// <summary>
	/// A connection with a slow uplink.
	/// </summary>
	/// <param name="socket">The socket.</param>
	/// <param name="slow">Whether it is slow now.</param>
	private sealed class SlowStream(Socket socket, Func<bool> slow) : NetworkStream(socket, true)
	{
		/// <summary>
		/// Writes slowly.
		/// </summary>
		/// <param name="buffer">The bytes.</param>
		/// <param name="cancellationToken">Stops writing.</param>
		/// <returns>A task.</returns>
		public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
		{
			while (buffer.Length > 0)
			{
				int count = Math.Min(buffer.Length, 16384);
				await base.WriteAsync(buffer[..count], cancellationToken);
				buffer = buffer[count..];
				if (slow())
				{
					await Task.Delay(TimeSpan.FromSeconds(count / 1_500_000d), cancellationToken);
				}
			}
		}
	}
}
