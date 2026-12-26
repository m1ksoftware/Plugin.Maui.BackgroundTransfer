// --------------------------------------------------------------------------------------------------------------------
// File:        ResumableSession.cs
// Project:     Plugin.Maui.BackgroundTransfer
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

using System.Globalization;
using System.Text;

namespace Plugin.Maui.BackgroundTransfer.Core;

/// <summary>
/// The next request of a resumable upload.
/// </summary>
internal enum ResumableStep
{
	/// <summary>
	/// Creates the upload on the server (<c>POST</c>).
	/// </summary>
	Create,

	/// <summary>
	/// Asks the bytes the server has (<c>HEAD</c>).
	/// </summary>
	Locate,

	/// <summary>
	/// Sends the bytes that follow (<c>PATCH</c>).
	/// </summary>
	Send,

	/// <summary>
	/// The server has the whole file.
	/// </summary>
	Done,
}

/// <summary>
/// What is kept of a resumable upload between its attempts.
/// </summary>
/// <param name="Uri">The address of the upload, or <see langword="null"/> before it is created.</param>
/// <param name="Sent">Whether its last bytes reached the network without an answer yet: when the server does not know the
/// upload anymore, it may have it whole.</param>
internal sealed record UploadPoint(Uri? Uri, bool Sent)
{
	/// <summary>
	/// Gets an upload not created yet.
	/// </summary>
	public static UploadPoint None { get; } = new(null, false);
}

/// <summary>
/// The tus protocol (1.0.0, creation extension) of an attempt: tells the next request, and moves on with each answer. The
/// engines only send the requests.
/// </summary>
internal sealed class ResumableSession
{
	/// <summary>
	/// The type of the body of the parts.
	/// </summary>
	public const string PartContentType = "application/offset+octet-stream";

	/// <summary>
	/// The header with the bytes the server has.
	/// </summary>
	public const string OffsetHeader = "Upload-Offset";

	/// <summary>
	/// The answers in a row that may bring no byte forward before the attempt fails.
	/// </summary>
	private const int MaxStalls = 3;

	/// <summary>
	/// The request.
	/// </summary>
	private readonly TransferRequest request;

	/// <summary>
	/// Keeps the upload for the next attempts.
	/// </summary>
	private readonly Action<UploadPoint> save;

	/// <summary>
	/// The upload, as last kept.
	/// </summary>
	private UploadPoint point;

	/// <summary>
	/// The answers in a row without a byte forward.
	/// </summary>
	private int stalls;

	/// <summary>
	/// The most bytes the server said it has, in this attempt.
	/// </summary>
	private long highest;

	/// <summary>
	/// Whether the upload was created again in this attempt (the server did not know it anymore).
	/// </summary>
	private bool createdAgain;

	/// <summary>
	/// Initializes a new instance of the <see cref="ResumableSession"/> class: creates the upload, or asks where it is.
	/// </summary>
	/// <param name="request">The request.</param>
	/// <param name="point">The upload, as kept by the attempts before.</param>
	/// <param name="save">Keeps the upload for the next attempts.</param>
	/// <exception cref="IOException">The file is missing or cannot be read.</exception>
	public ResumableSession(TransferRequest request, UploadPoint point, Action<UploadPoint> save)
	{
		this.request = request;
		this.point = point;
		this.save = save;
		this.Length = new FileInfo(request.BodyFilePath!).Length;
		this.Step = point.Uri == null ? ResumableStep.Create : ResumableStep.Locate;
	}

	/// <summary>
	/// Gets the next request.
	/// </summary>
	public ResumableStep Step { get; private set; }

	/// <summary>
	/// Gets the bytes of the file the server has.
	/// </summary>
	public long Offset { get; private set; }

	/// <summary>
	/// Gets the length of the file.
	/// </summary>
	public long Length { get; }

	/// <summary>
	/// Gets the bytes of the next part.
	/// </summary>
	public long Count => Math.Min(this.request.Resumable!.ChunkSize ?? long.MaxValue, this.Length - this.Offset);

	/// <summary>
	/// Gets a value indicating whether the next request sends the last part.
	/// </summary>
	public bool IsLast => this.Step == ResumableStep.Send && this.Offset + this.Count >= this.Length;

	/// <summary>
	/// Gets the method of the next request.
	/// </summary>
	public string Method => this.Step switch
	{
		ResumableStep.Create => "POST",
		ResumableStep.Locate => "HEAD",
		_ => "PATCH",
	};

	/// <summary>
	/// Gets the address of the next request.
	/// </summary>
	public Uri Target => this.Step == ResumableStep.Create ? this.request.Uri : this.point.Uri!;

	/// <summary>
	/// Tells whether a header is of the protocol: one of the app with its name is not sent.
	/// </summary>
	/// <param name="name">The name.</param>
	/// <returns><see langword="true"/> when it is.</returns>
	public static bool IsReserved(string name)
		=> name.StartsWith("Upload-", StringComparison.OrdinalIgnoreCase) || name.Equals("Tus-Resumable", StringComparison.OrdinalIgnoreCase)
			|| name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase);

	/// <summary>
	/// Goes back to a request already made by the system, when the app starts again with its answer (iOS).
	/// </summary>
	/// <param name="method">The method of the request.</param>
	/// <param name="offset">Its <see cref="OffsetHeader"/>, or <see langword="null"/>.</param>
	public void GoTo(string? method, string? offset)
	{
		this.Step = method switch
		{
			"POST" => ResumableStep.Create,
			"PATCH" => ResumableStep.Send,
			_ => ResumableStep.Locate,
		};
		this.Offset = Parse(offset) ?? 0;
	}

	/// <summary>
	/// Gives the headers of the next request: those of the app and those of the protocol.
	/// </summary>
	/// <returns>The headers.</returns>
	public Dictionary<string, string> Headers()
	{
		var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach ((string name, string value) in this.request.Headers.Where(h => !IsReserved(h.Key)))
		{
			headers[name] = value;
		}

		headers["Tus-Resumable"] = "1.0.0";
		if (this.Step == ResumableStep.Create)
		{
			headers["Upload-Length"] = this.Length.ToString(CultureInfo.InvariantCulture);
			headers["Upload-Metadata"] = this.Metadata();
		}
		else if (this.Step == ResumableStep.Send)
		{
			headers[OffsetHeader] = this.Offset.ToString(CultureInfo.InvariantCulture);
		}

		return headers;
	}

	/// <summary>
	/// The whole body of the last part reached the network.
	/// </summary>
	public void MarkSent()
	{
		if (this.IsLast && !this.point.Sent)
		{
			this.Keep(this.point with { Sent = true });
		}
	}

	/// <summary>
	/// Moves on with the answer of the server.
	/// </summary>
	/// <param name="status">The status.</param>
	/// <param name="header">Gives a header of the answer, or <see langword="null"/>.</param>
	/// <returns>The error that ends the attempt, or <see langword="null"/>: <see cref="Step"/> is the next request.</returns>
	public TransferError? Answer(int status, Func<string, string?> header)
	{
		bool success = status is >= 200 and < 300;
		return this.Step switch
		{
			ResumableStep.Create when success => this.Created(status, header("Location")),
			ResumableStep.Locate when success => this.Located(status, Parse(header(OffsetHeader)), Parse(header("Upload-Length"))),
			ResumableStep.Locate when status is 403 or 404 or 410 => this.Gone(status),
			ResumableStep.Send when success => Parse(header(OffsetHeader)) is long offset ? this.MoveTo(status, offset) : this.Ask(status),

			// Not the bytes the server waits for (e.g. it stored some of a part cut), or a part damaged: asked again
			ResumableStep.Send when status is 409 or 460 => this.Ask(status),
			ResumableStep.Send when status is 404 or 410 => this.CreateAgain(status),
			_ => Error(status, $"The server answered {status}."),
		};
	}

	/// <summary>
	/// Gives an error of the server.
	/// </summary>
	/// <param name="status">The status.</param>
	/// <param name="message">What happened.</param>
	/// <returns>The error.</returns>
	private static TransferError Error(int status, string message) => new(TransferErrorKind.HttpStatus, message, status);

	/// <summary>
	/// Reads a number of bytes.
	/// </summary>
	/// <param name="text">The text, or <see langword="null"/>.</param>
	/// <returns>The number, or <see langword="null"/> when missing or not valid.</returns>
	private static long? Parse(string? text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value : null;

	/// <summary>
	/// The upload was created.
	/// </summary>
	/// <param name="status">The status.</param>
	/// <param name="location">Its address.</param>
	/// <returns>The error, or <see langword="null"/>.</returns>
	private TransferError? Created(int status, string? location)
	{
		if (string.IsNullOrEmpty(location) || !Uri.TryCreate(this.request.Uri, location, out Uri? uri) || uri.Scheme is not ("http" or "https"))
		{
			return Error(status, "The server did not give the address of the upload: it does not support resumable uploads (tus) here.");
		}

		if (this.request.Uri.Scheme == "https" && uri.Scheme == "http")
		{
			// The headers (a token) and the file would go in clear
			return new(TransferErrorKind.SecureConnectionFailed, "The server gave an address without https for the upload.", status);
		}

		this.Keep(new UploadPoint(uri, false));
		this.Offset = 0;
		this.Step = this.Length == 0 ? ResumableStep.Done : ResumableStep.Send;
		return null;
	}

	/// <summary>
	/// The server told the bytes it has.
	/// </summary>
	/// <param name="status">The status.</param>
	/// <param name="offset">The bytes.</param>
	/// <param name="length">The length of the upload.</param>
	/// <returns>The error, or <see langword="null"/>.</returns>
	private TransferError? Located(int status, long? offset, long? length)
	{
		if (offset == null)
		{
			return Error(status, "The server did not tell the bytes it has.");
		}

		return length != null && length != this.Length ? Changed() : this.MoveTo(status, offset.Value);
	}

	/// <summary>
	/// Goes on from the bytes the server has.
	/// </summary>
	/// <param name="status">The status.</param>
	/// <param name="offset">The bytes.</param>
	/// <returns>The error, or <see langword="null"/>.</returns>
	private TransferError? MoveTo(int status, long offset)
	{
		if (offset > this.Length)
		{
			return Changed();
		}

		if (offset > this.highest)
		{
			// Forward for good: a server that goes back and forth between two offsets does not count
			this.highest = offset;
			this.stalls = 0;
		}
		else if (this.Step == ResumableStep.Send && ++this.stalls > MaxStalls)
		{
			return Error(status, "The server does not store the bytes sent.");
		}

		if (offset < this.Length && this.point.Sent)
		{
			this.Keep(this.point with { Sent = false });
		}

		this.Offset = offset;
		this.Step = offset == this.Length ? ResumableStep.Done : ResumableStep.Send;
		return null;
	}

	/// <summary>
	/// Asks the server the bytes it has.
	/// </summary>
	/// <param name="status">The status of its last answer.</param>
	/// <returns>The error when asked too many times, or <see langword="null"/>.</returns>
	private TransferError? Ask(int status)
	{
		if (++this.stalls > MaxStalls)
		{
			return Error(status, "The server and the app do not agree on the bytes sent.");
		}

		this.Step = ResumableStep.Locate;
		return null;
	}

	/// <summary>
	/// The server does not know the upload anymore (expired): created again, unless it may have ended with the file whole.
	/// </summary>
	/// <param name="status">The status.</param>
	/// <returns>The error, or <see langword="null"/>.</returns>
	private TransferError? Gone(int status)
		=> this.point.Sent && this.request.Idempotent != true
			? Error(status, "The whole file was sent, its answer was lost and the server does not know the upload anymore.") with { RequestFullySent = true }
			: this.CreateAgain(status);

	/// <summary>
	/// Starts again with a new upload, once for each attempt.
	/// </summary>
	/// <param name="status">The status.</param>
	/// <returns>The error, or <see langword="null"/>.</returns>
	private TransferError? CreateAgain(int status)
	{
		if (this.createdAgain)
		{
			return Error(status, "The server does not know the upload it created.");
		}

		this.createdAgain = true;
		this.Keep(new UploadPoint(null, false));
		this.Offset = 0;
		this.highest = 0;
		this.Step = ResumableStep.Create;
		return null;
	}

	/// <summary>
	/// Gives the error of a file that is not the one of the upload anymore.
	/// </summary>
	/// <returns>The error.</returns>
	private static TransferError Changed() => new(TransferErrorKind.LocalFile, "The length of the file changed after its upload was created.");

	/// <summary>
	/// Keeps the upload for the next attempts.
	/// </summary>
	/// <param name="value">The upload.</param>
	private void Keep(UploadPoint value)
	{
		this.point = value;
		this.save(value);
	}

	/// <summary>
	/// Gives the metadata of the upload: names, and values in base64.
	/// </summary>
	/// <returns>The header.</returns>
	private string Metadata()
	{
		var metadata = new Dictionary<string, string>(this.request.Resumable!.Metadata);
		metadata.TryAdd("filename", Path.GetFileName(this.request.BodyFilePath!));
		if (!string.IsNullOrEmpty(this.request.ContentType))
		{
			metadata.TryAdd("filetype", this.request.ContentType);
		}

		return string.Join(',', metadata.Select(m => m.Value.Length == 0 ? m.Key : $"{m.Key} {Convert.ToBase64String(Encoding.UTF8.GetBytes(m.Value))}"));
	}
}
