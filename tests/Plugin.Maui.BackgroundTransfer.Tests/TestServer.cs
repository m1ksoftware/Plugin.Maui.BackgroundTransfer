// --------------------------------------------------------------------------------------------------------------------
// File:        TestServer.cs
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
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Plugin.Maui.BackgroundTransfer.Tests;

/// <summary>
/// A real HTTP server on a free port of the machine, with the behaviours the tests need: echo of an upload, files with
/// ranges, slow responses, statuses, gzip, the count of the requests at the same time.
/// </summary>
internal sealed class TestServer : IAsyncDisposable
{
	/// <summary>
	/// The app of the server.
	/// </summary>
	private readonly WebApplication app;

	/// <summary>
	/// The requests in progress now.
	/// </summary>
	private int concurrent;

	/// <summary>
	/// The requests of the paths that cut the first one.
	/// </summary>
	private int cuts;

	/// <summary>
	/// Initializes a new instance of the <see cref="TestServer"/> class.
	/// </summary>
	/// <param name="app">The app of the server.</param>
	private TestServer(WebApplication app)
	{
		this.app = app;
	}

	/// <summary>
	/// Gets the address of the server.
	/// </summary>
	public Uri BaseAddress { get; private set; } = null!;

	/// <summary>
	/// Gets the most requests at the same time seen.
	/// </summary>
	public int MaxConcurrent { get; private set; }

	/// <summary>
	/// Gets the requests received, by path.
	/// </summary>
	public Dictionary<string, int> Hits { get; } = [];

	/// <summary>
	/// Gets or sets the statuses to answer to <c>/flaky</c> before a success.
	/// </summary>
	public Queue<int> FlakyStatuses { get; } = new();

	/// <summary>
	/// Gets or sets the token accepted by <c>/secure-echo</c> and <c>/secure-file</c>.
	/// </summary>
	public string ValidToken { get; set; } = "new";

	/// <summary>
	/// Gets the uploads of <c>/files</c> (tus), by id: their length, metadata and the bytes received.
	/// </summary>
	public Dictionary<string, (long Length, string Metadata, MemoryStream Content)> Uploads { get; } = [];

	/// <summary>
	/// Gets the requests to <c>/files</c>: method, offset and bytes received.
	/// </summary>
	public List<(string Method, long? Offset, long Received)> UploadRequests { get; } = [];

	/// <summary>
	/// Gets the statuses to answer to the next requests of a method to <c>/files</c>, instead of doing them.
	/// </summary>
	public Dictionary<string, Queue<int>> UploadStatuses { get; } = [];

	/// <summary>
	/// Gets or sets after how many bytes of the next part the connection is cut, or <see langword="null"/>.
	/// </summary>
	public int? CutUploadAfter { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether the answer of the last part is lost, once.
	/// </summary>
	public bool LoseLastAnswer { get; set; }

	/// <summary>
	/// Gets or sets the pause after each block of a part received.
	/// </summary>
	public TimeSpan UploadPause { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether <c>/files</c> wants the token.
	/// </summary>
	public bool SecureUploads { get; set; }

	/// <summary>
	/// The part being received of each upload: what stops it, and its end.
	/// </summary>
	private readonly Dictionary<string, (CancellationTokenSource Stop, Task Ended)> parts = [];

	/// <summary>
	/// Gets a value indicating whether some bytes of an upload of <c>/files</c> arrived.
	/// </summary>
	public bool HasUploadedBytes
	{
		get
		{
			lock (this.Uploads)
			{
				return this.Uploads.Values.Any(u => u.Content.Length > 0);
			}
		}
	}

	/// <summary>
	/// Gets the ETag of <c>/file</c>.
	/// </summary>
	public static string FileTag => "\"v1\"";

	/// <summary>
	/// Gets the content of <c>/file</c>.
	/// </summary>
	public byte[] FileContent { get; } = RandomNumberGenerator.GetBytes(1_500_000);

	/// <summary>
	/// Starts a server.
	/// </summary>
	/// <returns>The server.</returns>
	public static async Task<TestServer> StartAsync()
	{
		WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
		builder.WebHost.UseUrls("http://127.0.0.1:0");
		builder.Logging.ClearProviders();
		WebApplication app = builder.Build();
		var server = new TestServer(app);
		server.Map();
		await app.StartAsync();
		string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
		server.BaseAddress = new Uri(address + "/");
		return server;
	}

	/// <summary>
	/// Gives the address of a path.
	/// </summary>
	/// <param name="path">The path.</param>
	/// <returns>The address.</returns>
	public Uri At(string path) => new(this.BaseAddress, path);

	/// <summary>
	/// Tells whether a path received a request.
	/// </summary>
	/// <param name="path">The path.</param>
	/// <returns><see langword="true"/> when it did.</returns>
	public bool WasHit(string path)
	{
		lock (this.Hits)
		{
			return this.Hits.ContainsKey(path);
		}
	}

	/// <summary>
	/// Stops the server.
	/// </summary>
	/// <returns>A task that completes when stopped.</returns>
	public async ValueTask DisposeAsync() => await this.app.DisposeAsync();

	/// <summary>
	/// Compresses bytes with gzip.
	/// </summary>
	/// <param name="content">The bytes.</param>
	/// <returns>The bytes compressed.</returns>
	private static byte[] Zip(byte[] content)
	{
		using var stream = new MemoryStream();
		using (var gzip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionLevel.Fastest))
		{
			gzip.Write(content);
		}

		return stream.ToArray();
	}

	/// <summary>
	/// Tells whether a request has the token valid now.
	/// </summary>
	/// <param name="context">The request.</param>
	/// <returns><see langword="true"/> when it has.</returns>
	private bool Authorized(HttpContext context) => context.Request.Headers.Authorization.ToString() == $"Bearer {this.ValidToken}";

	/// <summary>
	/// A request of a resumable upload, one at a time for each upload: a new one stops the part still being received (its
	/// client went away), as the servers do, or both would write.
	/// </summary>
	/// <param name="context">The request.</param>
	/// <param name="id">The id of the upload.</param>
	/// <returns>A task.</returns>
	private async Task ServeUploadAloneAsync(HttpContext context, string id)
	{
		using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
		var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		(CancellationTokenSource Stop, Task Ended) before;
		lock (this.parts)
		{
			before = this.parts.GetValueOrDefault(id);
			this.parts[id] = (stop, ended.Task);
			if (before.Ended is { IsCompleted: false })
			{
				before.Stop.Cancel();
			}
		}

		try
		{
			await (before.Ended ?? Task.CompletedTask);
			await this.ServeUploadAsync(context, id, stop.Token);
		}
		catch (OperationCanceledException)
		{
			context.Abort();
		}
		finally
		{
			lock (this.parts)
			{
				ended.SetResult();
			}
		}
	}

	/// <summary>
	/// A server of resumable uploads (tus 1.0.0, creation).
	/// </summary>
	/// <param name="context">The request.</param>
	/// <param name="id">The id of the upload, or <see langword="null"/> to create one.</param>
	/// <param name="stop">Stops receiving a part.</param>
	/// <returns>A task.</returns>
	private async Task ServeUploadAsync(HttpContext context, string? id, CancellationToken stop)
	{
		string method = context.Request.Method;
		long? offset = context.Request.Headers["Upload-Offset"].ToString() is { Length: > 0 } text ? long.Parse(text, System.Globalization.CultureInfo.InvariantCulture) : null;
		context.Response.Headers["Tus-Resumable"] = "1.0.0";
		int? status = null;
		(long Length, string Metadata, MemoryStream Content) upload = (0, string.Empty, new MemoryStream());
		lock (this.Uploads)
		{
			if (context.Request.Headers["Tus-Resumable"] != "1.0.0")
			{
				status = 412;
			}
			else if (this.UploadStatuses.TryGetValue(method, out Queue<int>? statuses) && statuses.Count > 0)
			{
				status = statuses.Dequeue();
			}
			else if (this.SecureUploads && !this.Authorized(context))
			{
				status = 401;
			}
			else if (id != null && !this.Uploads.ContainsKey(id))
			{
				status = 404;
			}
			else if (id != null)
			{
				upload = this.Uploads[id];
				status = method == "HEAD" ? null : context.Request.ContentType != "application/offset+octet-stream" ? 415 : offset != upload.Content.Length ? 409 : null;
			}
		}

		long received = 0;
		if (status != null)
		{
			context.Response.StatusCode = status.Value;
		}
		else if (id == null)
		{
			string created = Guid.NewGuid().ToString("N");
			lock (this.Uploads)
			{
				this.Uploads[created] = (long.Parse(context.Request.Headers["Upload-Length"].ToString(), System.Globalization.CultureInfo.InvariantCulture), context.Request.Headers["Upload-Metadata"].ToString(), new MemoryStream());
			}

			context.Response.StatusCode = 201;
			context.Response.Headers.Location = "/files/" + created;
		}
		else if (method == "HEAD")
		{
			context.Response.Headers["Upload-Offset"] = $"{upload.Content.Length}";
			context.Response.Headers["Upload-Length"] = $"{upload.Length}";
		}
		else
		{
			byte[] buffer = new byte[65536];
			int read;
			int? cut = this.CutUploadAfter;
			TimeSpan pause = this.UploadPause;
			while ((read = await context.Request.Body.ReadAsync(buffer, stop)) > 0)
			{
				stop.ThrowIfCancellationRequested();
				upload.Content.Write(buffer, 0, read);
				received += read;
				if (received >= cut)
				{
					this.CutUploadAfter = null;
					break;
				}

				if (pause > TimeSpan.Zero)
				{
					await Task.Delay(pause, stop);
				}
			}

			bool lost = this.LoseLastAnswer && upload.Content.Length == upload.Length;
			if (lost || (cut != null && this.CutUploadAfter == null))
			{
				this.LoseLastAnswer &= !lost;
				lock (this.Uploads)
				{
					this.UploadRequests.Add((method, offset, received));
				}

				context.Abort();
				return;
			}

			context.Response.StatusCode = 204;
			context.Response.Headers["Upload-Offset"] = $"{upload.Content.Length}";
		}

		lock (this.Uploads)
		{
			this.UploadRequests.Add((method, offset, received));
		}
	}

	/// <summary>
	/// Maps the paths.
	/// </summary>
	private void Map()
	{
		this.app.Use(async (context, next) =>
		{
			lock (this.Hits)
			{
				this.Hits[context.Request.Path] = this.Hits.GetValueOrDefault(context.Request.Path) + 1;
				this.concurrent++;
				this.MaxConcurrent = Math.Max(this.MaxConcurrent, this.concurrent);
			}

			try
			{
				await next(context);
			}
			finally
			{
				lock (this.Hits)
				{
					this.concurrent--;
				}
			}
		});

		// The length and the hash of the body, as text
		this.app.MapPost("/echo", async (HttpContext context) =>
		{
			using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			byte[] buffer = new byte[65536];
			long length = 0;
			int read;
			while ((read = await context.Request.Body.ReadAsync(buffer)) > 0)
			{
				sha.AppendData(buffer, 0, read);
				length += read;
			}

			string type = context.Request.ContentType ?? string.Empty;
			string header = context.Request.Headers["X-Test"].ToString();
			return Results.Text($"{length};{Convert.ToHexString(sha.GetHashAndReset())};{type};{header}");
		});

		// A form read by ASP.NET Core: its fields, and the name, type, length and hash of its file
		this.app.MapPost("/form", async (HttpContext context) =>
		{
			IFormCollection form = await context.Request.ReadFormAsync();
			IFormFile sent = Assert.Single(form.Files);
			await using Stream content = sent.OpenReadStream();
			string hash = Convert.ToHexString(await SHA256.HashDataAsync(content));
			return Results.Text(string.Join('\n', form.Select(f => $"{f.Key}={f.Value}").Append($"{sent.Name};{sent.FileName};{sent.ContentType};{sent.Length};{hash}")));
		});
		this.app.MapPost("/moved-form", () => Results.Redirect("/form", permanent: false, preserveMethod: true));

		// Resumable uploads
		this.app.MapPost("/files", (HttpContext context) => this.ServeUploadAsync(context, null, context.RequestAborted));
		this.app.MapMethods("/files/{id}", ["HEAD", "PATCH"], (HttpContext context, string id) => this.ServeUploadAloneAsync(context, id));

		// The upload sent to another address with its body (307)
		this.app.MapPost("/moved", () => Results.Redirect("/echo", permanent: false, preserveMethod: true));

		// The same as /echo and /file, only with a valid token (otherwise 401)
		this.app.MapPost("/secure-echo", async (HttpContext context) =>
		{
			using var body = new MemoryStream();
			await context.Request.Body.CopyToAsync(body);
			return this.Authorized(context) ? Results.Text($"{body.Length}") : Results.Text("token expired", statusCode: 401);
		});
		this.app.MapGet("/secure-file", (HttpContext context) => this.Authorized(context)
			? Results.Bytes(this.FileContent, "application/octet-stream")
			: Results.Text("token expired", statusCode: 401));

		// The body read, then a long silence before answering
		this.app.MapPost("/slow-answer", async (HttpContext context) =>
		{
			await context.Request.Body.CopyToAsync(Stream.Null);
			await Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted);
			return Results.Text("late");
		});

		// A long silence before answering, for a download
		this.app.MapGet("/slow-answer-file", async (HttpContext context) =>
		{
			await Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted);
			return Results.Text("late");
		});

		// A cookie set, and the one received told back
		this.app.MapGet("/cookie", (HttpContext context) =>
		{
			context.Response.Cookies.Append("session", "first-user");
			return Results.Text(context.Request.Headers.Cookie.ToString());
		});

		// Compressed, cut half way the first time; a range is of the compressed bytes
		byte[] zipped = Zip(this.FileContent);
		this.app.MapGet("/gzip-cut", async (HttpContext context) =>
		{
			context.Response.Headers.ContentEncoding = "gzip";
			context.Response.Headers.ETag = FileTag;
			int from = 0;
			if (context.Request.Headers.Range.ToString() is { Length: > 0 } range)
			{
				from = Math.Min(int.Parse(range["bytes=".Length..].TrimEnd('-'), System.Globalization.CultureInfo.InvariantCulture), zipped.Length - 1);
				context.Response.StatusCode = 206;
				context.Response.Headers.ContentRange = $"bytes {from}-{zipped.Length - 1}/{zipped.Length}";
			}

			context.Response.ContentLength = zipped.Length - from;
			bool cut = Interlocked.Increment(ref this.cuts) == 1;
			await context.Response.Body.WriteAsync(zipped.AsMemory(from, cut ? zipped.Length / 2 : zipped.Length - from));
			await context.Response.Body.FlushAsync();
			if (cut)
			{
				await Task.Delay(200);
				context.Abort();
			}
		});

		// Cut half way the first time, then a range that is not the one asked (from 0)
		this.app.MapGet("/wrong-range", async (HttpContext context) =>
		{
			context.Response.Headers.ETag = FileTag;
			context.Response.ContentLength = this.FileContent.Length;
			if (context.Request.Headers.Range.Count > 0)
			{
				context.Response.StatusCode = 206;
				context.Response.Headers.ContentRange = $"bytes 0-{this.FileContent.Length - 1}/{this.FileContent.Length}";
			}

			bool cut = Interlocked.Increment(ref this.cuts) == 1;
			await context.Response.Body.WriteAsync(this.FileContent.AsMemory(0, cut ? 500_000 : this.FileContent.Length));
			await context.Response.Body.FlushAsync();
			if (cut)
			{
				await Task.Delay(200);
				context.Abort();
			}
		});

		// Half the file, then silence
		this.app.MapGet("/stall", async (HttpContext context) =>
		{
			context.Response.ContentLength = this.FileContent.Length;
			await context.Response.Body.WriteAsync(this.FileContent.AsMemory(0, 100_000));
			await context.Response.Body.FlushAsync();
			await Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted);
		});

		// The file, with ranges and a strong ETag (If-Range)
		this.app.MapGet("/file", () => Results.Bytes(this.FileContent, "application/octet-stream", enableRangeProcessing: true, entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue(FileTag)));

		// The file, slowly (for pause and cancel)
		this.app.MapGet("/slow-file", async (HttpContext context) =>
		{
			context.Response.ContentLength = this.FileContent.Length;
			for (int offset = 0; offset < this.FileContent.Length; offset += 50_000)
			{
				await context.Response.Body.WriteAsync(this.FileContent.AsMemory(offset, Math.Min(50_000, this.FileContent.Length - offset)), context.RequestAborted);
				await context.Response.Body.FlushAsync(context.RequestAborted);
				await Task.Delay(100, context.RequestAborted);
			}
		});

		// A SOAP-like fault
		this.app.MapPost("/fault", () => Results.Text("<fault>broken</fault>", "text/xml", statusCode: 500));

		// Statuses from the queue, then a success
		this.app.MapGet("/flaky", () =>
		{
			lock (this.FlakyStatuses)
			{
				return this.FlakyStatuses.Count > 0 ? Results.StatusCode(this.FlakyStatuses.Dequeue()) : Results.Text("ok");
			}
		});

		// A text compressed with gzip
		this.app.MapGet("/gzip", async (HttpContext context) =>
		{
			context.Response.Headers.ContentEncoding = "gzip";
			context.Response.ContentType = "text/plain";
			await using var gzip = new System.IO.Compression.GZipStream(context.Response.Body, System.IO.Compression.CompressionLevel.Fastest);
			await gzip.WriteAsync("compressed text"u8.ToArray());
		});

		// Held for a while (for the concurrency)
		this.app.MapGet("/hold", async (HttpContext context) =>
		{
			await Task.Delay(300, context.RequestAborted);
			return Results.Text("held");
		});
	}
}
