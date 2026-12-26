// --------------------------------------------------------------------------------------------------------------------
// File:        Program.cs
// Project:     TransferServer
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

// The server of the showcase: an upload answered with its length and hash, a file of 20 MB with ranges, the same file
// slowly, a busy server (503 twice per key), an upload that wants a token of the last minute, a form, resumable uploads.
WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://0.0.0.0:5099");
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = null);
WebApplication app = builder.Build();

string file = Path.Combine(Path.GetTempPath(), "transfer-showcase-20mb.bin");
if (!File.Exists(file))
{
	byte[] data = new byte[20 << 20];
	new Random(7).NextBytes(data);
	File.WriteAllBytes(file, data);
}

var busy = new ConcurrentDictionary<string, int>();

app.MapPost("/upload", async (HttpContext context) =>
{
	using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
	byte[] buffer = new byte[81920];
	long length = 0;
	int read;
	while ((read = await context.Request.Body.ReadAsync(buffer)) > 0)
	{
		sha.AppendData(buffer, 0, read);
		length += read;
	}

	app.Logger.LogInformation("Upload of {Length} bytes", length);
	return Results.Text($"{length};{Convert.ToHexString(sha.GetHashAndReset())}");
});

// Stored without a body in the answer, as many storages do
app.MapPost("/empty-upload", async (HttpContext context) =>
{
	await context.Request.Body.CopyToAsync(Stream.Null);
	return Results.StatusCode(204);
});

// A token valid for a minute, and an upload that refuses the others (401): the app renews it by itself
app.MapGet("/token", () => $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}");
app.MapPost("/secure-upload", async (HttpContext context) =>
{
	await context.Request.Body.CopyToAsync(Stream.Null);
	string token = context.Request.Headers.Authorization.ToString().Replace("Bearer ", string.Empty, StringComparison.Ordinal);
	bool valid = long.TryParse(token, out long issued) && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - issued < 60;
	app.Logger.LogInformation("Upload with token {Token}: {Outcome}", token, valid ? "accepted" : "refused");
	return valid ? Results.Text("stored") : Results.Text("The token expired.", statusCode: 401);
});

app.MapGet("/download", () => Results.File(file, "application/octet-stream", enableRangeProcessing: true));

app.MapGet("/slow-download", async (HttpContext context) =>
{
	await using FileStream stream = File.OpenRead(file);
	long start = 0;

	// A strong validator: the app resumes a partial download only with it (If-Range)
	string etag = $"\"{File.GetLastWriteTimeUtc(file).Ticks:x}-{stream.Length:x}\"";
	context.Response.Headers.ETag = etag;
	string ifRange = context.Request.Headers.IfRange.ToString();
	if (context.Request.Headers.Range.ToString() is string range && range.StartsWith("bytes=", StringComparison.Ordinal)
		&& (ifRange.Length == 0 || ifRange == etag))
	{
		start = long.Parse(range[6..].TrimEnd('-'));
		context.Response.StatusCode = 206;
		context.Response.Headers.ContentRange = $"bytes {start}-{stream.Length - 1}/{stream.Length}";
	}

	stream.Position = start;
	context.Response.ContentLength = stream.Length - start;
	byte[] buffer = new byte[20_000];
	int read;
	while ((read = await stream.ReadAsync(buffer, context.RequestAborted)) > 0)
	{
		await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
		await Task.Delay(100, context.RequestAborted);
	}
});

app.MapGet("/busy", (string key) => busy.AddOrUpdate(key, 1, (_, n) => n + 1) <= 2
	? Results.StatusCode(503)
	: Results.File(file, "application/octet-stream"));

// A form (multipart/form-data): its fields, and the name, type, length and hash of its file
app.MapPost("/form", async (HttpContext context) =>
{
	IFormCollection form = await context.Request.ReadFormAsync();
	IFormFile sent = form.Files[0];
	await using Stream content = sent.OpenReadStream();
	string answer = string.Join('\n', form.Select(f => $"{f.Key}={f.Value}").Append($"{sent.Name};{sent.FileName};{sent.ContentType};{sent.Length};{Convert.ToHexString(await SHA256.HashDataAsync(content))}"));
	app.Logger.LogInformation("Form: {Answer}", answer);
	return Results.Text(answer);
});

// Resumable uploads (tus 1.0.0, creation) at about 2 MB/s, to interrupt them: the least a server has to do. For a real
// one see https://tus.io/implementations
var uploads = new ConcurrentDictionary<string, long>();
string folder = Path.Combine(Path.GetTempPath(), "transfer-showcase-uploads");
Directory.CreateDirectory(folder);
app.MapPost("/files", (HttpContext context) =>
{
	string id = Guid.NewGuid().ToString("N");
	uploads[id] = long.Parse(context.Request.Headers["Upload-Length"].ToString());
	File.WriteAllBytes(Path.Combine(folder, id), []);
	app.Logger.LogInformation("Upload {Id} created: {Length} bytes, {Metadata}", id, uploads[id], context.Request.Headers["Upload-Metadata"].ToString());
	context.Response.Headers["Tus-Resumable"] = "1.0.0";
	return Results.Created("/files/" + id, null);
});
app.MapMethods("/files/{id}", ["HEAD", "PATCH"], async (HttpContext context, string id) =>
{
	context.Response.Headers["Tus-Resumable"] = "1.0.0";
	if (!uploads.TryGetValue(id, out long length))
	{
		return Results.NotFound();
	}

	string path = Path.Combine(folder, id);
	long offset = new FileInfo(path).Length;
	if (context.Request.Method == "PATCH")
	{
		if (context.Request.Headers["Upload-Offset"] != $"{offset}")
		{
			return Results.Conflict();
		}

		// Whatever arrives is kept, also when the connection is lost
		app.Logger.LogInformation("Upload {Id} goes on from {Offset}", id, offset);
		FileStream target;
		try
		{
			target = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
		}
		catch (IOException)
		{
			return Results.StatusCode(423);
		}

		await using (target)
		{
			byte[] buffer = new byte[100_000];
			int read;
			while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
			{
				await target.WriteAsync(buffer.AsMemory(0, read));
				await target.FlushAsync();
				await Task.Delay(50);
			}

			offset = target.Length;
		}

		if (offset == length)
		{
			app.Logger.LogInformation("Upload {Id} complete: {Hash}", id, Convert.ToHexString(await SHA256.HashDataAsync(File.OpenRead(path))));
		}
	}

	context.Response.Headers["Upload-Offset"] = $"{offset}";
	context.Response.Headers["Upload-Length"] = $"{length}";
	context.Response.Headers.CacheControl = "no-store";
	return context.Request.Method == "PATCH" ? Results.NoContent() : Results.Ok();
});

app.Run();
