// --------------------------------------------------------------------------------------------------------------------
// File:        ManagedTransferRunnerTests.cs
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

using System.Security.Cryptography;
using Plugin.Maui.BackgroundTransfer.Core;

namespace Plugin.Maui.BackgroundTransfer.Tests;

/// <summary>
/// Tests of the managed engine against a real server: bodies and responses on files, resume, timeouts, errors by kind.
/// </summary>
public sealed class ManagedTransferRunnerTests : IAsyncLifetime
{
	/// <summary>
	/// The folder of the files of a test.
	/// </summary>
	private readonly string folder = Path.Combine(Path.GetTempPath(), $"bt-runner-{Guid.NewGuid():N}");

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
	/// Stops the server and deletes the files.
	/// </summary>
	/// <returns>A task.</returns>
	public async ValueTask DisposeAsync()
	{
		await this.server.DisposeAsync();
		Directory.Delete(this.folder, true);
	}

	/// <summary>
	/// An upload sends the whole file with its type and headers, tells the progress up to the total, and keeps the
	/// response on its file.
	/// </summary>
	[Fact]
	public async Task Upload_BodyFromFileResponseOnFile()
	{
		byte[] content = RandomNumberGenerator.GetBytes(3_000_000);
		string body = this.WriteFile("body.bin", content);
		var request = new TransferRequest("u", TransferKind.Upload, this.server.At("echo"))
		{
			BodyFilePath = body,
			ContentType = "application/soap+xml; charset=utf-8",
			Headers = new Dictionary<string, string> { ["X-Test"] = "yes" },
		};
		long last = 0;
		long? total = null;

		TransferOutcome outcome = await Runner().RunAsync(request, this.PathOf("response.txt"), (b, t) => (last, total) = (b, t), TestContext.Current.CancellationToken);

		Assert.Null(outcome.Error);
		Assert.Equal(200, outcome.StatusCode);
		Assert.Equal($"3000000;{Convert.ToHexString(SHA256.HashData(content))};application/soap+xml; charset=utf-8;yes", File.ReadAllText(outcome.ResponseFile!));
		Assert.Equal((3_000_000L, (long?)3_000_000), (last, total));
		Assert.False(File.Exists(this.PathOf("response.txt.part")));
	}

	/// <summary>
	/// A download cut halfway leaves its part and the validator of the file; the next attempt asks the rest (Range with
	/// If-Range) and the file is whole, the validator gone.
	/// </summary>
	[Fact]
	public async Task Download_ResumedWithRange()
	{
		string target = this.PartOf("file.bin", this.server.FileContent[..600_000], TestServer.FileTag);
		var request = new TransferRequest("d", TransferKind.Download, this.server.At("file")) { ResponseFilePath = target };
		long first = -1;

		TransferOutcome outcome = await Runner().RunAsync(request, target, (b, _) => first = first < 0 ? b : first, TestContext.Current.CancellationToken);

		Assert.Null(outcome.Error);
		Assert.Equal(206, outcome.StatusCode);
		Assert.Equal(this.server.FileContent, File.ReadAllBytes(target));
		Assert.True(first >= 600_000);
		Assert.False(File.Exists(target + ".part.validator"));
	}

	/// <summary>
	/// The file changed on the server (another validator), or the part has no validator: the download starts again from
	/// zero and the file is whole.
	/// </summary>
	/// <param name="validator">The validator kept with the part, or <see langword="null"/>.</param>
	[Theory]
	[InlineData("\"v0\"")]
	[InlineData(null)]
	public async Task Download_NotResumedWhenNotSame(string? validator)
	{
		string target = this.PartOf("changed.bin", new byte[600_000], validator);
		var request = new TransferRequest("d", TransferKind.Download, this.server.At("file")) { ResponseFilePath = target };

		TransferOutcome outcome = await Runner().RunAsync(request, target, (_, _) => { }, TestContext.Current.CancellationToken);

		Assert.Null(outcome.Error);
		Assert.Equal(200, outcome.StatusCode);
		Assert.Equal(this.server.FileContent, File.ReadAllBytes(target));
	}

	/// <summary>
	/// The part is longer than the file on the server (416): it is dropped and the download starts again in the same
	/// attempt.
	/// </summary>
	[Fact]
	public async Task Download_RangeRefused_StartsAgain()
	{
		string target = this.PartOf("long.bin", new byte[this.server.FileContent.Length + 10], TestServer.FileTag);
		var request = new TransferRequest("d", TransferKind.Download, this.server.At("file")) { ResponseFilePath = target };

		TransferOutcome outcome = await Runner().RunAsync(request, target, (_, _) => { }, TestContext.Current.CancellationToken);

		Assert.Null(outcome.Error);
		Assert.Equal(200, outcome.StatusCode);
		Assert.Equal(this.server.FileContent, File.ReadAllBytes(target));
	}

	/// <summary>
	/// An error status while resuming leaves the part as it was (for the next attempt); the body of the error goes on a
	/// file of its own, not on the one of the app.
	/// </summary>
	[Fact]
	public async Task Download_ErrorStatus_KeepsPart()
	{
		byte[] part = RandomNumberGenerator.GetBytes(100_000);
		string target = this.PartOf("flaky.bin", part, TestServer.FileTag);
		this.server.FlakyStatuses.Enqueue(500);
		var request = new TransferRequest("d", TransferKind.Download, this.server.At("flaky")) { ResponseFilePath = target };

		TransferOutcome outcome = await Runner().RunAsync(request, target, (_, _) => { }, TestContext.Current.CancellationToken);

		Assert.Equal(TransferErrorKind.HttpStatus, outcome.Error?.Kind);
		Assert.Equal(part, File.ReadAllBytes(target + ".part"));
		Assert.True(File.Exists(target + ".part.validator"));
		Assert.False(File.Exists(target));
		Assert.Equal(target + ".error", outcome.ResponseFile);
		Assert.True(File.Exists(outcome.ResponseFile));
	}

	/// <summary>
	/// The engine tells once that the whole body reached the connection; not when the connection could not be opened.
	/// </summary>
	[Fact]
	public async Task Upload_RequestSentTold()
	{
		string body = this.WriteFile("sent.bin", new byte[500_000]);
		var request = new TransferRequest("u", TransferKind.Upload, this.server.At("echo")) { BodyFilePath = body };
		var refused = new TransferRequest("u", TransferKind.Upload, new Uri("http://127.0.0.1:1/")) { BodyFilePath = body };
		int told = 0;
		int toldRefused = 0;

		TransferOutcome outcome = await Runner().RunAsync(request, this.PathOf("sent.txt"), (_, _) => { }, TestContext.Current.CancellationToken, () => told++);
		TransferOutcome failed = await Runner().RunAsync(refused, this.PathOf("refused.txt"), (_, _) => { }, TestContext.Current.CancellationToken, () => toldRefused++);

		Assert.Null(outcome.Error);
		Assert.Equal(1, told);
		Assert.NotNull(failed.Error);
		Assert.False(failed.Error!.RequestFullySent);
		Assert.Equal(0, toldRefused);
	}

	/// <summary>
	/// A response that stops moving fails with the timeout of inactivity; its part stays for the resume.
	/// </summary>
	[Fact]
	public async Task Download_IdleTimeout()
	{
		string target = this.PathOf("stall.bin");
		var request = new TransferRequest("d", TransferKind.Download, this.server.At("stall")) { ResponseFilePath = target };

		TransferOutcome outcome = await Runner().RunAsync(request, target, (_, _) => { }, TestContext.Current.CancellationToken);

		Assert.Equal(TransferErrorKind.IdleTimeout, outcome.Error?.Kind);
		Assert.True(outcome.Error!.IsTransient);
		Assert.False(File.Exists(target));
		Assert.True(File.Exists(target + ".part"));
	}

	/// <summary>
	/// A server that reads the request but does not answer in time: timeout of the response, with the request sent.
	/// </summary>
	[Fact]
	public async Task Upload_ResponseTimeoutAfterSent()
	{
		string body = this.WriteFile("body.bin", new byte[200_000]);
		var request = new TransferRequest("u", TransferKind.Upload, this.server.At("slow-answer")) { BodyFilePath = body };

		TransferOutcome outcome = await Runner().RunAsync(request, this.PathOf("r"), (_, _) => { }, TestContext.Current.CancellationToken);

		Assert.Equal(TransferErrorKind.ResponseTimeout, outcome.Error?.Kind);
		Assert.True(outcome.Error!.RequestFullySent);
	}

	/// <summary>
	/// A connection cut while receiving (a raw server that sends a part of the body and resets the socket): connection
	/// lost. The reset comes after the part was received: a reset that overtakes the data may be dropped by the system
	/// (seen on macOS, also without the library), and then only the idle timeout ends the download.
	/// </summary>
	[Fact]
	public async Task Download_ConnectionLost()
	{
		using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
		listener.Start();
		int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
		var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		Task serving = Task.Run(async () =>
		{
			using System.Net.Sockets.TcpClient client = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
			System.Net.Sockets.NetworkStream stream = client.GetStream();
			byte[] buffer = new byte[4096];
			_ = await stream.ReadAsync(buffer, TestContext.Current.CancellationToken);
			await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 1000000\r\n\r\n"u8.ToArray(), TestContext.Current.CancellationToken);
			await stream.WriteAsync(new byte[300_000], TestContext.Current.CancellationToken);
			await received.Task.WaitAsync(TestContext.Current.CancellationToken);
			client.Client.LingerState = new System.Net.Sockets.LingerOption(true, 0);
		},
		TestContext.Current.CancellationToken);
		string target = this.PathOf("broken.bin");
		var request = new TransferRequest("d", TransferKind.Download, new Uri($"http://127.0.0.1:{port}/broken")) { ResponseFilePath = target };

		TransferOutcome outcome = await Runner(TimeSpan.FromSeconds(10)).RunAsync(
			request,
			target,
			(bytes, _) =>
			{
				if (bytes >= 300_000)
				{
					received.TrySetResult();
				}
			},
			TestContext.Current.CancellationToken);
		await serving;

		Assert.Equal(TransferErrorKind.ConnectionLost, outcome.Error?.Kind);
		Assert.True(outcome.Error!.IsTransient);
	}

	/// <summary>
	/// A port without a server: host unreachable.
	/// </summary>
	[Fact]
	public async Task Connect_Refused()
	{
		int port;
		using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
		{
			listener.Start();
			port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
		}

		var request = new TransferRequest("d", TransferKind.Download, new Uri($"http://127.0.0.1:{port}/x")) { ResponseFilePath = this.PathOf("x") };

		TransferOutcome outcome = await Runner().RunAsync(request, this.PathOf("x"), (_, _) => { }, TestContext.Current.CancellationToken);

		Assert.Equal(TransferErrorKind.HostUnreachable, outcome.Error?.Kind);
		Assert.False(outcome.Error!.RequestFullySent);
	}

	/// <summary>
	/// An error status keeps its response on the file (e.g. a SOAP fault) and tells the status.
	/// </summary>
	[Fact]
	public async Task Upload_ErrorStatusKeepsResponse()
	{
		string body = this.WriteFile("body.bin", new byte[10]);
		var request = new TransferRequest("u", TransferKind.Upload, this.server.At("fault")) { BodyFilePath = body };

		TransferOutcome outcome = await Runner().RunAsync(request, this.PathOf("fault.xml"), (_, _) => { }, TestContext.Current.CancellationToken);

		Assert.Equal(TransferErrorKind.HttpStatus, outcome.Error?.Kind);
		Assert.Equal(500, outcome.StatusCode);
		Assert.Equal("<fault>broken</fault>", File.ReadAllText(outcome.ResponseFile!));
	}

	/// <summary>
	/// A body file missing: error of the local file, nothing sent.
	/// </summary>
	[Fact]
	public async Task Upload_MissingBody()
	{
		var request = new TransferRequest("u", TransferKind.Upload, this.server.At("echo")) { BodyFilePath = this.PathOf("missing.bin") };

		TransferOutcome outcome = await Runner().RunAsync(request, this.PathOf("r"), (_, _) => { }, TestContext.Current.CancellationToken);

		Assert.Equal(TransferErrorKind.LocalFile, outcome.Error?.Kind);
		Assert.False(this.server.Hits.ContainsKey("/echo"));
	}

	/// <summary>
	/// A compressed response is written expanded.
	/// </summary>
	[Fact]
	public async Task Download_Gzip()
	{
		var request = new TransferRequest("d", TransferKind.Download, this.server.At("gzip")) { ResponseFilePath = this.PathOf("g.txt"), AcceptCompressedResponse = true };

		TransferOutcome outcome = await Runner().RunAsync(request, this.PathOf("g.txt"), (_, _) => { }, TestContext.Current.CancellationToken);

		Assert.Null(outcome.Error);
		Assert.Equal("compressed text", File.ReadAllText(this.PathOf("g.txt")));
	}

	/// <summary>
	/// A form has its fields and the file, whatever their names; it is sent whole again to another address (307).
	/// </summary>
	/// <param name="path">The path of the server.</param>
	[Theory]
	[InlineData("form")]
	[InlineData("moved-form")]
	public async Task Multipart_FieldsAndFile(string path)
	{
		byte[] content = RandomNumberGenerator.GetBytes(1_000_000);
		var request = new TransferRequest("m", TransferKind.Upload, this.server.At(path))
		{
			BodyFilePath = this.WriteFile("photo.jpg", content),
			ContentType = "image/jpeg",
			Headers = new Dictionary<string, string> { ["Content-Type"] = "text/plain" },
			Multipart = new MultipartForm
			{
				FileFieldName = "photo",
				FileName = "perché \"no\"\r\nX: 1.jpg",
				Fields = new Dictionary<string, string> { ["album"] = "città\n2", ["empty"] = "" },
			},
		};
		(long Sent, long? Total) last = default;

		TransferOutcome outcome = await Runner().RunAsync(request, this.PathOf("r"), (b, t) => last = (b, t), TestContext.Current.CancellationToken);

		Assert.Null(outcome.Error);
		Assert.Equal(
			$"album=città\n2\nempty=\nphoto;perché %22no%22%0D%0AX: 1.jpg;image/jpeg;1000000;{Convert.ToHexString(SHA256.HashData(content))}",
			File.ReadAllText(outcome.ResponseFile!));
		Assert.Equal(last.Total, last.Sent);
		Assert.True(last.Sent > 1_000_000);
	}

	/// <summary>
	/// A resumable upload is created with its length and metadata, sent (in parts when asked), and its address is told; an
	/// empty file is only created.
	/// </summary>
	/// <param name="length">The length of the file.</param>
	/// <param name="chunk">The size of the parts, or <see langword="null"/>.</param>
	/// <param name="parts">The parts expected.</param>
	[Theory]
	[InlineData(1_000_000, null, 1)]
	[InlineData(1_000_000, 400_000L, 3)]
	[InlineData(0, null, 0)]
	public async Task Resumable_Sent(int length, long? chunk, int parts)
	{
		byte[] content = RandomNumberGenerator.GetBytes(length);
		TransferRequest request = this.Resumable("video.bin", content, new ResumableUpload { ChunkSize = chunk, Metadata = new Dictionary<string, string> { ["album"] = "città" } });
		UploadPoint? point = null;
		int sent = 0;
		(long Sent, long? Total) last = default;

		TransferOutcome outcome = await Runner().RunAsync(request, this.PathOf("r"), (b, t) => last = (b, t), TestContext.Current.CancellationToken, () => sent++, null, p => point = p);

		Assert.Null(outcome.Error);
		Assert.True(File.Exists(outcome.ResponseFile));
		(string id, var upload) = Assert.Single(this.server.Uploads);
		Assert.Equal(content, upload.Content.ToArray());
		Assert.Equal(length, upload.Length);
		Assert.Equal($"album {Base64("città")},filename {Base64("video.bin")},filetype {Base64("video/mp4")}", upload.Metadata);
		Assert.Equal(this.server.At("files/" + id), point!.Uri);
		Assert.Equal(parts, this.server.UploadRequests.Count(r => r.Method == "PATCH"));
		Assert.Equal(Math.Min(parts, 1), sent);
		Assert.Equal(parts == 0 ? (0L, null) : (length, (long?)length), last);
	}

	/// <summary>
	/// After a cut the next attempt sends only the bytes the server does not have.
	/// </summary>
	[Fact]
	public async Task Resumable_GoesOnAfterCut()
	{
		byte[] content = RandomNumberGenerator.GetBytes(5_000_000);
		TransferRequest request = this.Resumable("big.bin", content);
		UploadPoint point = new(null, false);
		this.server.CutUploadAfter = 1_000_000;

		TransferOutcome first = await Runner().RunAsync(request, this.PathOf("r"), (_, _) => { }, TestContext.Current.CancellationToken, null, point, p => point = p);
		long had = Assert.Single(this.server.Uploads).Value.Content.Length;
		TransferOutcome second = await Runner().RunAsync(request, this.PathOf("r"), (_, _) => { }, TestContext.Current.CancellationToken, null, point, p => point = p);

		Assert.Equal(TransferErrorKind.ConnectionLost, first.Error?.Kind);
		Assert.Null(second.Error);
		Assert.Equal(content, Assert.Single(this.server.Uploads).Value.Content.ToArray());
		Assert.Equal(("PATCH", (long?)had, content.Length - had), this.server.UploadRequests[^1]);
	}

	/// <summary>
	/// The whole file stored but its answer lost: the next attempt asks and ends, without sending anything.
	/// </summary>
	[Fact]
	public async Task Resumable_LastAnswerLost()
	{
		TransferRequest request = this.Resumable("f.bin", RandomNumberGenerator.GetBytes(300_000));
		UploadPoint point = new(null, false);
		this.server.LoseLastAnswer = true;

		TransferOutcome first = await Runner().RunAsync(request, this.PathOf("r"), (_, _) => { }, TestContext.Current.CancellationToken, null, point, p => point = p);
		Assert.True(point.Sent);
		TransferOutcome second = await Runner().RunAsync(request, this.PathOf("r"), (_, _) => { }, TestContext.Current.CancellationToken, null, point, p => point = p);

		Assert.NotNull(first.Error);
		Assert.Null(second.Error);
		Assert.Equal(["POST", "PATCH", "HEAD"], this.server.UploadRequests.Select(r => r.Method));
	}

	/// <summary>
	/// An upload the server does not know anymore is created again; not when its whole file was sent and the answer lost:
	/// it may have ended.
	/// </summary>
	/// <param name="sent">Whether the whole file had been sent.</param>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Resumable_Gone(bool sent)
	{
		byte[] content = RandomNumberGenerator.GetBytes(300_000);
		TransferRequest request = this.Resumable("f.bin", content);

		TransferOutcome outcome = await Runner().RunAsync(request, this.PathOf("r"), (_, _) => { }, TestContext.Current.CancellationToken, null, new UploadPoint(this.server.At("files/expired"), sent));

		if (sent)
		{
			Assert.Equal((404, true), (outcome.Error?.StatusCode, outcome.Error?.RequestFullySent));
			Assert.Empty(this.server.Uploads);
		}
		else
		{
			Assert.Null(outcome.Error);
			Assert.Equal(content, Assert.Single(this.server.Uploads).Value.Content.ToArray());
		}
	}

	/// <summary>
	/// A conflict on the bytes (409) asks the server and goes on; a server that always refuses ends the attempt.
	/// </summary>
	/// <param name="conflicts">The conflicts answered.</param>
	/// <param name="succeeds">Whether the upload ends well.</param>
	[Theory]
	[InlineData(1, true)]
	[InlineData(50, false)]
	public async Task Resumable_Conflict(int conflicts, bool succeeds)
	{
		TransferRequest request = this.Resumable("f.bin", RandomNumberGenerator.GetBytes(300_000));
		this.server.UploadStatuses["PATCH"] = new Queue<int>(Enumerable.Repeat(409, conflicts));

		TransferOutcome outcome = await Runner().RunAsync(request, this.PathOf("r"), (_, _) => { }, TestContext.Current.CancellationToken);

		Assert.Equal(succeeds ? null : 409, outcome.Error?.StatusCode);
		Assert.True(this.server.UploadRequests.Count < 12);
	}

	/// <summary>
	/// A server without the protocol, a file changed meanwhile, and an address without https are errors.
	/// </summary>
	[Fact]
	public async Task Resumable_Refused()
	{
		TransferRequest request = this.Resumable("f.bin", [1, 2, 3]);
		var elsewhere = new TransferRequest("x", TransferKind.Upload, this.server.At("echo")) { BodyFilePath = request.BodyFilePath, Resumable = new() };
		TransferOutcome notSupported = await Runner().RunAsync(elsewhere, this.PathOf("r"), (_, _) => { }, TestContext.Current.CancellationToken);
		Assert.Equal((TransferErrorKind.HttpStatus, 200), (notSupported.Error!.Kind, notSupported.Error.StatusCode));

		UploadPoint point = new(null, false);
		this.server.CutUploadAfter = 1;
		await Runner().RunAsync(request, this.PathOf("r"), (_, _) => { }, TestContext.Current.CancellationToken, null, point, p => point = p);
		File.WriteAllBytes(request.BodyFilePath!, [1, 2, 3, 4]);
		TransferOutcome changed = await Runner().RunAsync(request, this.PathOf("r"), (_, _) => { }, TestContext.Current.CancellationToken, null, point);
		Assert.Equal(TransferErrorKind.LocalFile, changed.Error?.Kind);

		var secure = new TransferRequest("x", TransferKind.Upload, new Uri("https://example.com/files/")) { BodyFilePath = request.BodyFilePath, Resumable = new() };
		var session = new ResumableSession(secure, new UploadPoint(null, false), _ => { });
		Assert.Equal(TransferErrorKind.SecureConnectionFailed, session.Answer(201, _ => "http://example.com/files/1")?.Kind);
		Assert.Null(session.Answer(201, _ => "1"));
		Assert.Equal(new Uri("https://example.com/files/1"), session.Target);
	}

	/// <summary>
	/// The headers of the protocol are its own, whatever the app sets; a request found again by the system goes on from its
	/// offset (iOS).
	/// </summary>
	[Fact]
	public void Resumable_HeadersAndRestart()
	{
		var request = new TransferRequest("x", TransferKind.Upload, new Uri("https://example.com/files"))
		{
			BodyFilePath = this.WriteFile("f.bin", new byte[100]),
			Resumable = new ResumableUpload { ChunkSize = 30 },
			Headers = new Dictionary<string, string> { ["authorization"] = "a", ["upload-offset"] = "9", ["Content-Type"] = "text/plain" },
		};
		var session = new ResumableSession(request, new UploadPoint(new Uri("https://example.com/files/1"), false), _ => { });
		session.GoTo("PATCH", "60");

		Assert.Equal(["authorization=a", "Tus-Resumable=1.0.0", "Upload-Offset=60"], session.Headers().Select(h => $"{h.Key}={h.Value}"));
		Assert.False(session.IsLast);
		Assert.Null(session.Answer(204, _ => "90"));
		Assert.Equal((90, 10, true), (session.Offset, session.Count, session.IsLast));
		Assert.Null(session.Answer(204, _ => "100"));
		Assert.Equal(ResumableStep.Done, session.Step);
	}

	/// <summary>
	/// A body written on a file (iOS) is the same that is sent: a part of the file, or the form around it.
	/// </summary>
	[Fact]
	public async Task Body_WrittenOnFile()
	{
		byte[] content = RandomNumberGenerator.GetBytes(200_000);
		TransferRequest request = this.Resumable("f.bin", content);
		var session = new ResumableSession(request, new UploadPoint(new Uri("https://example.com/files/1"), false), _ => { });
		session.GoTo("PATCH", "50000");
		await using (BodyStream part = BodyStream.Open(request, session).Body)
		{
			await part.WriteToAsync(this.PathOf("part"), TestContext.Current.CancellationToken);
		}

		var form = new TransferRequest("x", TransferKind.Upload, new Uri("https://example.com")) { BodyFilePath = request.BodyFilePath, Multipart = new() };
		(BodyStream body, string type) = BodyStream.Open(form, null);
		await using (body)
		{
			await body.WriteToAsync(this.PathOf("form"), TestContext.Current.CancellationToken);
			Assert.Equal(body.Length, new FileInfo(this.PathOf("form")).Length);
		}

		string boundary = type["multipart/form-data; boundary=".Length..];
		byte[] written = File.ReadAllBytes(this.PathOf("form"));
		Assert.Equal(content[50_000..], File.ReadAllBytes(this.PathOf("part")));
		Assert.StartsWith($"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"f.bin\"\r\n", System.Text.Encoding.ASCII.GetString(written, 0, 200));
		Assert.EndsWith($"\r\n--{boundary}--\r\n", System.Text.Encoding.ASCII.GetString(written, written.Length - 100, 100));
		Assert.True(written.AsSpan().IndexOf(content) > 0);
	}

	/// <summary>
	/// A stop of the caller throws, it is not an error of the transfer.
	/// </summary>
	[Fact]
	public async Task Stop_Throws()
	{
		var request = new TransferRequest("d", TransferKind.Download, this.server.At("slow-file")) { ResponseFilePath = this.PathOf("s") };
		using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner().RunAsync(request, this.PathOf("s"), (_, _) => { }, stop.Token));
	}

	/// <summary>
	/// Gives an engine with short timeouts.
	/// </summary>
	/// <param name="idle">The timeout of inactivity, or <see langword="null"/> for 1 second.</param>
	/// <returns>The engine.</returns>
	private static ManagedTransferRunner Runner(TimeSpan? idle = null)
		=> new(null, new BackgroundTransferOptions { IdleTimeout = idle ?? TimeSpan.FromSeconds(1), ResponseTimeout = TimeSpan.FromSeconds(1.5) }, TimeProvider.System);

	/// <summary>
	/// Gives a text in base64.
	/// </summary>
	/// <param name="text">The text.</param>
	/// <returns>The base64.</returns>
	private static string Base64(string text) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));

	/// <summary>
	/// Gives a resumable upload.
	/// </summary>
	/// <param name="name">The name of its file.</param>
	/// <param name="content">Its content.</param>
	/// <param name="resumable">Its settings, or <see langword="null"/> for the default ones.</param>
	/// <returns>The request.</returns>
	private TransferRequest Resumable(string name, byte[] content, ResumableUpload? resumable = null)
		=> new("t", TransferKind.Upload, this.server.At("files")) { BodyFilePath = this.WriteFile(name, content), ContentType = "video/mp4", Resumable = resumable ?? new() };

	/// <summary>
	/// Gives a path in the folder of the test.
	/// </summary>
	/// <param name="name">The name.</param>
	/// <returns>The path.</returns>
	private string PathOf(string name) => Path.Combine(this.folder, name);

	/// <summary>
	/// Writes the part of a download and, when given, its validator.
	/// </summary>
	/// <param name="name">The name of the target.</param>
	/// <param name="part">The bytes of the part.</param>
	/// <param name="validator">The validator, or <see langword="null"/>.</param>
	/// <returns>The target.</returns>
	private string PartOf(string name, byte[] part, string? validator)
	{
		string target = this.PathOf(name);
		File.WriteAllBytes(target + ".part", part);
		if (validator != null)
		{
			File.WriteAllText(target + ".part.validator", validator);
		}

		return target;
	}

	/// <summary>
	/// Writes a file in the folder of the test.
	/// </summary>
	/// <param name="name">The name.</param>
	/// <param name="content">The content.</param>
	/// <returns>The path.</returns>
	private string WriteFile(string name, byte[] content)
	{
		string path = this.PathOf(name);
		File.WriteAllBytes(path, content);
		return path;
	}
}
