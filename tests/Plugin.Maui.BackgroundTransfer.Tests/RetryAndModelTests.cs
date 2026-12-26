// --------------------------------------------------------------------------------------------------------------------
// File:        RetryAndModelTests.cs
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

using Plugin.Maui.BackgroundTransfer.Core;

namespace Plugin.Maui.BackgroundTransfer.Tests;

/// <summary>
/// Tests of the pure parts: the decisions after an attempt, the pauses, the progress, the paths, the records, the
/// validation of the requests.
/// </summary>
public sealed class RetryAndModelTests
{
	/// <summary>
	/// A moment of the tests.
	/// </summary>
	private static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

	/// <summary>
	/// A success ends the transfer; an error that may pass is retried after the pause; a final error ends it.
	/// </summary>
	[Fact]
	public void Decide_SuccessTransientAndFinal()
	{
		TransferRequest get = Download();
		var policy = new TransferRetryPolicy();

		Assert.Equal(TransferState.Completed, RetryDecision.Decide(get, policy, 1, Now, new(200, "r", null), Now).State);
		RetryDecision lost = RetryDecision.Decide(get, policy, 1, Now, Error(TransferErrorKind.ConnectionLost), Now);
		Assert.Equal(TransferState.Retrying, lost.State);
		Assert.Equal(Now + TimeSpan.FromSeconds(5), lost.NextAttemptAt);
		Assert.Equal(TransferState.Failed, RetryDecision.Decide(get, policy, 1, Now, Error(TransferErrorKind.SecureConnectionFailed), Now).State);
		Assert.Equal(TransferState.Failed, RetryDecision.Decide(get, policy, 1, Now, Error(TransferErrorKind.LocalFile), Now).State);
	}

	/// <summary>
	/// The statuses retried are only those of the policy (busy, gateways); the others are final.
	/// </summary>
	[Fact]
	public void Decide_Statuses()
	{
		TransferRequest get = Download();
		var policy = new TransferRetryPolicy();

		Assert.Equal(TransferState.Retrying, RetryDecision.Decide(get, policy, 1, Now, new(503, "r", null), Now).State);
		Assert.Equal(TransferState.Failed, RetryDecision.Decide(get, policy, 1, Now, new(500, "r", null), Now).State);
		Assert.Equal(TransferErrorKind.HttpStatus, RetryDecision.Decide(get, policy, 1, Now, new(404, "r", null), Now).Error?.Kind);
	}

	/// <summary>
	/// The attempts and the time of the retries are limited; a stop of the system does not count.
	/// </summary>
	[Fact]
	public void Decide_Limits()
	{
		TransferRequest get = Download();
		var policy = new TransferRetryPolicy { MaxAttempts = 3, MaxRetryDuration = TimeSpan.FromMinutes(10) };

		Assert.Equal(TransferState.Failed, RetryDecision.Decide(get, policy, 3, Now, Error(TransferErrorKind.ConnectionLost), Now).State);
		Assert.Equal(TransferState.Failed, RetryDecision.Decide(get, policy, 1, Now - TimeSpan.FromMinutes(10), Error(TransferErrorKind.ConnectionLost), Now).State);
		RetryDecision interrupted = RetryDecision.Decide(get, policy, 3, Now, TransferOutcome.InterruptedBySystem("stop"), Now);
		Assert.Equal(TransferState.Retrying, interrupted.State);
		Assert.Equal(Now, interrupted.NextAttemptAt);
	}

	/// <summary>
	/// A POST sent entirely is not repeated (the server may have done the work), unless the policy says so; a GET is.
	/// </summary>
	[Fact]
	public void Decide_RequestFullySent()
	{
		var sent = new TransferOutcome(null, null, new TransferError(TransferErrorKind.ResponseTimeout, "late", null, true));
		var upload = new TransferRequest("u", TransferKind.Upload, new Uri("https://example.com/")) { BodyFilePath = "b" };

		Assert.Equal(TransferState.Failed, RetryDecision.Decide(upload, new TransferRetryPolicy(), 1, Now, sent, Now).State);
		Assert.Equal(TransferState.Retrying, RetryDecision.Decide(upload, new TransferRetryPolicy { RetryWhenRequestSent = true }, 1, Now, sent, Now).State);
		Assert.Equal(TransferState.Retrying, RetryDecision.Decide(Download(), new TransferRetryPolicy(), 1, Now, sent, Now).State);
	}

	/// <summary>
	/// A POST marked idempotent (a download asked with a body) is retried after its request was sent; a GET marked not
	/// idempotent is not.
	/// </summary>
	[Fact]
	public void Decide_IdempotentFlag()
	{
		var sent = new TransferOutcome(null, null, new TransferError(TransferErrorKind.ConnectionLost, "lost", null, true));
		var post = new TransferRequest("d", TransferKind.Download, new Uri("https://example.com/")) { Method = "POST", ResponseFilePath = "f" };

		Assert.Equal(TransferState.Failed, RetryDecision.Decide(post, new TransferRetryPolicy(), 1, Now, sent, Now).State);
		Assert.Equal(TransferState.Retrying, RetryDecision.Decide(new TransferRequest("d", TransferKind.Download, new Uri("https://example.com/")) { Method = "POST", ResponseFilePath = "f", Idempotent = true }, new TransferRetryPolicy(), 1, Now, sent, Now).State);
		Assert.Equal(TransferState.Failed, RetryDecision.Decide(new TransferRequest("d", TransferKind.Download, new Uri("https://example.com/")) { ResponseFilePath = "f", Idempotent = false }, new TransferRetryPolicy(), 1, Now, sent, Now).State);
		Assert.True(post.EffectiveIdempotent is false && Download().EffectiveIdempotent);
	}

	/// <summary>
	/// 503 and 429 are retried also for a POST sent entirely (the server did not do the work); 502 and 504 are not (it
	/// may have done it).
	/// </summary>
	[Fact]
	public void Decide_BusyAfterSent()
	{
		var upload = new TransferRequest("u", TransferKind.Upload, new Uri("https://example.com/")) { BodyFilePath = "b" };
		Assert.Equal(TransferState.Retrying, RetryDecision.Decide(upload, new TransferRetryPolicy(), 1, Now, SentStatus(503), Now).State);
		Assert.Equal(TransferState.Retrying, RetryDecision.Decide(upload, new TransferRetryPolicy(), 1, Now, SentStatus(429), Now).State);
		Assert.Equal(TransferState.Failed, RetryDecision.Decide(upload, new TransferRetryPolicy(), 1, Now, SentStatus(502), Now).State);
		Assert.Equal(TransferState.Failed, RetryDecision.Decide(upload, new TransferRetryPolicy(), 1, Now, SentStatus(504), Now).State);
	}

	/// <summary>
	/// The pauses grow up to the longest one.
	/// </summary>
	[Fact]
	public void Policy_Delays()
	{
		var policy = new TransferRetryPolicy { InitialDelay = TimeSpan.FromSeconds(5), BackoffFactor = 2, MaxDelay = TimeSpan.FromSeconds(30) };

		Assert.Equal([0d, 5, 10, 20, 30, 30], [.. Enumerable.Range(1, 6).Select(a => policy.DelayBefore(a).TotalSeconds)]);
	}

	/// <summary>
	/// The fraction and the time left, only when they can be told.
	/// </summary>
	[Fact]
	public void Progress_FractionAndTimeLeft()
	{
		Assert.Equal(0.25, new TransferProgress(25, 100, 5).Fraction);
		Assert.Equal(TimeSpan.FromSeconds(15), new TransferProgress(25, 100, 5).EstimatedTimeLeft);
		Assert.Null(new TransferProgress(25, null, 5).Fraction);
		Assert.Null(new TransferProgress(25, 100, 0).EstimatedTimeLeft);
	}

	/// <summary>
	/// The speed over the last seconds, not from the start; a new attempt starts again.
	/// </summary>
	[Fact]
	public void Meter_Window()
	{
		var meter = new ProgressMeter(TimeSpan.FromSeconds(2));

		Assert.Equal(0, meter.Add(Now, 0));
		Assert.Equal(1000, meter.Add(Now.AddSeconds(1), 1000), 1);
		meter.Add(Now.AddSeconds(2), 2000);
		Assert.Equal(100, meter.Add(Now.AddSeconds(5), 2300), 1);
		Assert.Equal(0, meter.Add(Now.AddSeconds(6), 10));
	}

	/// <summary>
	/// The paths under the folders of the app are kept relative to them, and found again after the folders moved (an iOS
	/// update); the others stay as they are.
	/// </summary>
	[Fact]
	public void Roots_RelativeAndMoved()
	{
		var before = new PathRoots("/data/old/Library", "/data/old/Caches");
		var after = new PathRoots("/data/new/Library", "/data/new/Caches");

		string? stored = before.ToStored("/data/old/Library/attachments/a.jpg");
		string? cached = before.ToStored("/data/old/Caches/x.b64");

		Assert.Equal("{appdata}/attachments/a.jpg", stored);
		Assert.Equal("/data/new/Library/attachments/a.jpg", after.FromStored(stored));
		Assert.Equal("/data/new/Caches/x.b64", after.FromStored(cached));
		Assert.Equal("/elsewhere/b.pdf", after.FromStored(before.ToStored("/elsewhere/b.pdf")));
		Assert.Null(after.FromStored(null));
	}

	/// <summary>
	/// The responses of the library follow its folder, also those saved when it was in the data of the app; the other files
	/// there stay where they are.
	/// </summary>
	[Fact]
	public void Roots_ResponsesFollowTheFolder()
	{
		var before = new PathRoots("/data/files", "/data/cache");
		var after = new PathRoots("/data/files", "/data/cache", "/data/no_backup/background-transfers/responses");

		string? old = before.ToStored("/data/files/background-transfers/responses/a.body");
		string? stored = after.ToStored("/data/no_backup/background-transfers/responses/b.body");

		Assert.Equal("/data/no_backup/background-transfers/responses/a.body", after.FromStored(old));
		Assert.Equal("{responses}/b.body", stored);
		Assert.Equal("/data/no_backup/background-transfers/responses/b.body", after.FromStored(stored));
		Assert.Equal("/data/files/background-transfers/mine.bin", after.FromStored(before.ToStored("/data/files/background-transfers/mine.bin")));
	}

	/// <summary>
	/// The records of a previous version are moved once to the new folder, with the responses; nothing to move, or a new
	/// folder already there, changes nothing; when they cannot be moved the previous folder stays in use.
	/// </summary>
	[Fact]
	public void Store_MovedFromThePreviousFolder()
	{
		string root = Path.Combine(Path.GetTempPath(), $"bt-move-{Guid.NewGuid():N}");
		string from = Path.Combine(root, "files", TransferStore.DefaultFolderName);
		string to = Path.Combine(root, "no_backup", TransferStore.DefaultFolderName);
		try
		{
			Assert.Equal(to, TransferStore.MoveFolder(from, to));
			Assert.False(Directory.Exists(to));

			var old = new TransferStore(from);
			var request = new TransferRequest("m:1", TransferKind.Download, new Uri("https://example.com/f"));
			old.Save(new TransferRecord { Request = StoredRequest.From(request, new PathRoots(null, null)), State = TransferState.Queued });
			Directory.CreateDirectory(old.ResponsesFolder);
			File.WriteAllText(Path.Combine(old.ResponsesFolder, "a.body"), "ok");

			// The place of the parent folder taken by a file: it cannot be moved
			File.WriteAllText(Path.Combine(root, "no_backup"), string.Empty);
			Assert.Equal(from, TransferStore.MoveFolder(from, to));
			Assert.Single(new TransferStore(from).LoadAll());
			File.Delete(Path.Combine(root, "no_backup"));

			Assert.Equal(to, TransferStore.MoveFolder(from, to));
			Assert.False(Directory.Exists(from));
			var moved = new TransferStore(to);
			Assert.Equal("m:1", Assert.Single(moved.LoadAll()).Id);
			Assert.Equal("ok", File.ReadAllText(Path.Combine(moved.ResponsesFolder, "a.body")));

			// Both there (e.g. a previous version installed again for a while): the new one holds
			Directory.CreateDirectory(from);
			Assert.Equal(to, TransferStore.MoveFolder(from, to));
			Assert.Single(moved.LoadAll());
		}
		finally
		{
			Directory.Delete(root, true);
		}
	}

	/// <summary>
	/// The form and the resumable upload are kept with the request; a resumable upload can always be sent again.
	/// </summary>
	[Fact]
	public void Store_FormAndResumable()
	{
		string folder = Path.Combine(Path.GetTempPath(), $"bt-store-{Guid.NewGuid():N}");
		var roots = new PathRoots(null, null);
		try
		{
			var store = new TransferStore(folder);
			var form = new TransferRequest("form", TransferKind.Upload, new Uri("https://example.com/up"))
			{
				BodyFilePath = "/tmp/body",
				Multipart = new MultipartForm { FileFieldName = "photo", FileName = "a.jpg", Fields = new Dictionary<string, string> { ["b"] = "1", ["a"] = "2" } },
			};
			var resumable = new TransferRequest("tus", TransferKind.Upload, new Uri("https://example.com/files"))
			{
				BodyFilePath = "/tmp/body",
				Resumable = new ResumableUpload { ChunkSize = 5, Metadata = new Dictionary<string, string> { ["album"] = "7" } },
			};
			store.Save(new TransferRecord { Request = StoredRequest.From(form, roots) });
			store.Save(new TransferRecord { Request = StoredRequest.From(resumable, roots), UploadUri = "https://example.com/files/1", UploadSent = true });

			List<TransferRecord> records = store.LoadAll();
			TransferRequest formRead = records.Single(r => r.Id == "form").Request.ToRequest(roots);
			TransferRecord tus = records.Single(r => r.Id == "tus");
			TransferRequest tusRead = tus.Request.ToRequest(roots);

			Assert.Equal(("photo", "a.jpg"), (formRead.Multipart!.FileFieldName, formRead.Multipart.FileName));
			Assert.Equal(["b", "a"], formRead.Multipart.Fields.Keys);
			Assert.False(formRead.EffectiveIdempotent);
			Assert.Equal((5L, "7"), (tusRead.Resumable!.ChunkSize, tusRead.Resumable.Metadata["album"]));
			Assert.Equal(("https://example.com/files/1", true), (tus.UploadUri, tus.UploadSent));
			Assert.True(tusRead.EffectiveIdempotent);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	/// <summary>
	/// A form and a resumable upload that cannot be sent are refused when enqueued.
	/// </summary>
	[Fact]
	public void Validate_FormAndResumable()
	{
		TransferRequest Create(TransferKind kind = TransferKind.Upload, MultipartForm? form = null, ResumableUpload? resumable = null, string? method = null, string? type = null)
			=> new("x", kind, new Uri("https://example.com")) { BodyFilePath = "/b", ResponseFilePath = "/r", Multipart = form, Resumable = resumable, Method = method, ContentType = type };

		Create(form: new(), type: "image/jpeg").Validate();
		Create(resumable: new()).Validate();
		Assert.Throws<ArgumentException>(() => Create(TransferKind.Download, form: new()).Validate());
		Assert.Throws<ArgumentException>(() => Create(TransferKind.Download, resumable: new()).Validate());
		Assert.Throws<ArgumentException>(() => Create(form: new(), resumable: new()).Validate());
		Assert.Throws<ArgumentException>(() => Create(resumable: new(), method: "PUT").Validate());
		Assert.Throws<ArgumentException>(() => Create(resumable: new() { ChunkSize = 0 }).Validate());
		Assert.Throws<ArgumentException>(() => Create(resumable: new() { Metadata = new Dictionary<string, string> { ["a b"] = "1" } }).Validate());
		Assert.Throws<ArgumentException>(() => Create(form: new() { FileFieldName = "" }).Validate());
		Assert.Throws<ArgumentException>(() => Create(form: new(), type: "a/b\r\nX: 1").Validate());
	}

	/// <summary>
	/// The records are written and read back whole; a damaged one is deleted; a record deleted is gone.
	/// </summary>
	[Fact]
	public void Store_SaveLoadDelete()
	{
		string folder = Path.Combine(Path.GetTempPath(), $"bt-store-{Guid.NewGuid():N}");
		var store = new TransferStore(folder);
		var roots = new PathRoots(null, null);
		var request = new TransferRequest("a:1", TransferKind.Upload, new Uri("https://example.com/up"))
		{
			BodyFilePath = "/tmp/body",
			Headers = new Dictionary<string, string> { ["X-Test"] = "1" },
			RetryPolicy = new TransferRetryPolicy { MaxAttempts = 4 },
			Metadata = new Dictionary<string, string> { ["report"] = "42" },
			Idempotent = true,
		};
		try
		{
			store.Save(new TransferRecord
			{
				Request = StoredRequest.From(request, roots),
				State = TransferState.Retrying,
				Attempt = 2,
				Error = new TransferError(TransferErrorKind.ConnectionLost, "lost", null, true),
				RequestSent = true,
				DeliveryAttempts = 2,
			});
			File.WriteAllText(Path.Combine(folder, "broken.json"), "{ not json");

			TransferRecord loaded = Assert.Single(store.LoadAll());
			TransferRequest back = loaded.Request.ToRequest(roots);

			Assert.Equal(TransferState.Retrying, loaded.State);
			Assert.True(loaded.Error!.RequestFullySent);
			Assert.Equal("1", back.Headers["X-Test"]);
			Assert.Equal("42", back.Metadata["report"]);
			Assert.Equal(4, back.RetryPolicy!.MaxAttempts);
			Assert.True(back.Idempotent);
			Assert.True(loaded.RequestSent);
			Assert.Equal(2, loaded.DeliveryAttempts);
			Assert.Contains(503, back.RetryPolicy.RetryableStatusCodes);
			Assert.False(File.Exists(Path.Combine(folder, "broken.json")));

			store.Delete("a:1");
			Assert.Empty(store.LoadAll());
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	/// <summary>
	/// The requests not valid are refused: id, address, files, body.
	/// </summary>
	[Fact]
	public void Request_Validation()
	{
		var uri = new Uri("https://example.com/");

		Assert.Throws<ArgumentException>(() => new TransferRequest("bad id", TransferKind.Download, uri) { ResponseFilePath = "r" }.Validate());
		Assert.Throws<ArgumentException>(() => new TransferRequest("a", TransferKind.Download, new Uri("ftp://example.com/")) { ResponseFilePath = "r" }.Validate());
		Assert.Throws<ArgumentException>(() => new TransferRequest("a", TransferKind.Upload, uri).Validate());
		Assert.Throws<ArgumentException>(() => new TransferRequest("a", TransferKind.Download, uri).Validate());
		Assert.Throws<ArgumentException>(() => new TransferRequest("a", TransferKind.Download, uri) { ResponseFilePath = "r", Body = new byte[70_000] }.Validate());
		Assert.Equal("POST", new TransferRequest("a", TransferKind.Upload, uri).EffectiveMethod);
		Assert.Equal("PUT", new TransferRequest("a", TransferKind.Upload, uri) { Method = "put" }.EffectiveMethod);
	}

	/// <summary>
	/// Gives a download.
	/// </summary>
	/// <returns>The request.</returns>
	private static TransferRequest Download() => new("d", TransferKind.Download, new Uri("https://example.com/f")) { ResponseFilePath = "f" };

	/// <summary>
	/// Gives the outcome of a status answered after the whole request was sent.
	/// </summary>
	/// <param name="code">The status.</param>
	/// <returns>The outcome.</returns>
	private static TransferOutcome SentStatus(int code) => new(code, "r", new TransferError(TransferErrorKind.HttpStatus, "s", code, true));

	/// <summary>
	/// Gives the outcome of an error.
	/// </summary>
	/// <param name="kind">The kind.</param>
	/// <returns>The outcome.</returns>
	private static TransferOutcome Error(TransferErrorKind kind) => new(null, null, new TransferError(kind, kind.ToString()));
}
