// --------------------------------------------------------------------------------------------------------------------
// File:        TransferRequest.cs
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

namespace Plugin.Maui.BackgroundTransfer;

/// <summary>
/// A transfer to do: where, what, and what the app wants to know back. It is kept by the library until the transfer ends
/// and the app was told (<see cref="ITransferHandler"/>), also across restarts of the app.
/// </summary>
/// <remarks>
/// <para>
/// The files must stay where they are until the transfer ends: the body is read when the transfer starts (again after a
/// failure). Paths under the folders of the app data and of the cache are kept relative to them, so they survive the
/// moves of the container of an iOS app at its updates.
/// </para>
/// <para>
/// Nothing secret should go in <see cref="Metadata"/>: it is written on a file of the library. The headers are kept as
/// well, so a token in them is on the device until the transfer is forgotten
/// (<see cref="IBackgroundTransferManager.ForgetAsync"/>).
/// </para>
/// </remarks>
/// <param name="id">The id chosen by the app, unique among the transfers not yet forgotten (letters, digits, <c>-_.:</c>).</param>
/// <param name="kind">What the transfer moves.</param>
/// <param name="uri">The address, <c>http</c> or <c>https</c>.</param>
public sealed class TransferRequest(string id, TransferKind kind, Uri uri)
{
	/// <summary>
	/// The methods that can be repeated without doing the work twice.
	/// </summary>
	private static readonly HashSet<string> IdempotentMethods = new(StringComparer.Ordinal) { "GET", "HEAD", "PUT", "DELETE", "OPTIONS" };

	/// <summary>
	/// Gets the id chosen by the app.
	/// </summary>
	public string Id { get; } = id;

	/// <summary>
	/// Gets what the transfer moves.
	/// </summary>
	public TransferKind Kind { get; } = kind;

	/// <summary>
	/// Gets the address.
	/// </summary>
	public Uri Uri { get; } = uri;

	/// <summary>
	/// Gets or sets the method; <see langword="null"/> (default) for <c>POST</c> (upload) or <c>GET</c> (download).
	/// </summary>
	public string? Method { get; init; }

	/// <summary>
	/// Gets or sets the headers of the request.
	/// </summary>
	public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

	/// <summary>
	/// Gets or sets the type of the body (<c>Content-Type</c>), e.g. <c>application/soap+xml; charset=utf-8</c>.
	/// </summary>
	public string? ContentType { get; init; }

	/// <summary>
	/// Gets or sets the file sent as the body: required for an upload; for a download an optional body (on iOS at most
	/// <see cref="MaxDownloadBodySize"/>, read when the transfer starts).
	/// </summary>
	public string? BodyFilePath { get; init; }

	/// <summary>
	/// Gets or sets the form an upload sends its file in (<c>multipart/form-data</c>); <see langword="null"/> (default) to
	/// send the file as the whole body. <c>new()</c> is a form with the field <c>file</c> only.
	/// </summary>
	public MultipartForm? Multipart { get; init; }

	/// <summary>
	/// Gets or sets how an upload interrupted goes on from the bytes the server has, with the tus protocol, when the server
	/// supports it; <see langword="null"/> (default) for a normal upload, which starts again. <c>new()</c> is enough to
	/// enable it. Not together with <see cref="Method"/> nor <see cref="Multipart"/>.
	/// </summary>
	public ResumableUpload? Resumable { get; init; }

	/// <summary>
	/// Gets or sets a small body given in memory, for a download (e.g. a SOAP request), instead of
	/// <see cref="BodyFilePath"/>: at most <see cref="MaxDownloadBodySize"/>.
	/// </summary>
	public byte[]? Body { get; init; }

	/// <summary>
	/// Gets or sets the file that receives the response: required for a download (written only when the transfer ends, so
	/// neither a failure nor the body of an error status touches a file already there); for an upload <see langword="null"/>
	/// for a file of the library (<see cref="TransferResult.ResponseFilePath"/>), deleted when the transfer is forgotten.
	/// </summary>
	public string? ResponseFilePath { get; init; }

	/// <summary>
	/// Gets or sets a value indicating whether a metered network (mobile data) may be used (default <see langword="true"/>).
	/// </summary>
	public bool AllowMeteredNetwork { get; init; } = true;

	/// <summary>
	/// Gets or sets a value indicating whether a download interrupted goes on from the bytes already received (default
	/// <see langword="true"/>), with a <c>Range</c> request: only for a <c>GET</c> without body, when the server supports it
	/// (otherwise it starts again).
	/// </summary>
	public bool ResumeDownload { get; init; } = true;

	/// <summary>
	/// Gets or sets a value indicating whether the response may come compressed (<c>Accept-Encoding: gzip, deflate</c>,
	/// default <see langword="false"/>): fewer bytes on the network, but no progress in percent when the length is not
	/// known. iOS always accepts compressed responses.
	/// </summary>
	public bool AcceptCompressedResponse { get; init; }

	/// <summary>
	/// Gets or sets when the transfer starts again after a failure; <see langword="null"/> for
	/// <see cref="BackgroundTransferOptions.DefaultRetryPolicy"/>.
	/// </summary>
	public TransferRetryPolicy? RetryPolicy { get; init; }

	/// <summary>
	/// Gets or sets a value indicating whether the request can be sent again without doing the work twice;
	/// <see langword="null"/> (default) to tell it from the method (<c>GET</c>, <c>HEAD</c>, <c>PUT</c>, <c>DELETE</c> and
	/// <c>OPTIONS</c> are). Set it to <see langword="true"/> for a <c>POST</c> that only reads (e.g. a download asked with a
	/// SOAP body): it is then retried also after its whole request reached the server. A <see cref="Resumable"/> upload can
	/// always be sent again.
	/// </summary>
	public bool? Idempotent { get; init; }

	/// <summary>
	/// Gets or sets the title of the transfer in the notifications of the system (e.g. the name of the file), or
	/// <see langword="null"/>.
	/// </summary>
	public string? Title { get; init; }

	/// <summary>
	/// Gets or sets the data of the app, given back with the transfer (small: ids, names; nothing secret).
	/// </summary>
	public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();

	/// <summary>
	/// Gets the largest body of a download (64 KB): iOS takes it in memory with the request.
	/// </summary>
	public static int MaxDownloadBodySize => 64 * 1024;

	/// <summary>
	/// Gets the method used: the one given, or <c>POST</c> for an upload and <c>GET</c> for a download.
	/// </summary>
	public string EffectiveMethod => string.IsNullOrWhiteSpace(this.Method) ? (this.Kind == TransferKind.Upload ? "POST" : "GET") : this.Method.Trim().ToUpperInvariant();

	/// <summary>
	/// Gets a value indicating whether the request can be sent again without doing the work twice: <see cref="Idempotent"/>,
	/// or the method when it is not set; always for a <see cref="Resumable"/> upload.
	/// </summary>
	public bool EffectiveIdempotent => this.Resumable != null || (this.Idempotent ?? IdempotentMethods.Contains(this.EffectiveMethod));

	/// <summary>
	/// Gets a value indicating whether a download interrupted can go on from its bytes: a <c>GET</c> without body that asks
	/// it, and without a <c>Range</c> of the app (the one of the library counts from the start of the file).
	/// </summary>
	internal bool CanResumeDownload => this.Kind == TransferKind.Download && this.ResumeDownload && this.EffectiveMethod == "GET"
		&& this.BodyFilePath == null && this.Body == null && !this.Headers.Keys.Contains("Range", StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Checks headers: a name or a value that is not valid would be dropped, or write other headers in the request.
	/// </summary>
	/// <param name="headers">The headers.</param>
	/// <exception cref="ArgumentException">One is not valid.</exception>
	internal static void ValidateHeaders(IEnumerable<KeyValuePair<string, string>> headers)
	{
		foreach ((string name, string value) in headers)
		{
			if (string.IsNullOrEmpty(name) || !name.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c)))
			{
				throw new ArgumentException($"'{name}' is not the name of a header.", nameof(Headers));
			}

			if (!IsHeaderValue(value))
			{
				// Without the value: it may be a token
				throw new ArgumentException($"The value of the header '{name}' is missing, or has a new line or another control character.", nameof(Headers));
			}
		}
	}

	/// <summary>
	/// Tells whether a text can be the value of a header: no control characters, but the tab.
	/// </summary>
	/// <param name="value">The text.</param>
	/// <returns><see langword="true"/> when it can.</returns>
	private static bool IsHeaderValue(string? value) => value != null && !value.Any(c => char.IsControl(c) && c != '\t');

	/// <summary>
	/// Checks the request.
	/// </summary>
	/// <exception cref="ArgumentException">A value is missing or not valid.</exception>
	internal void Validate()
	{
		if (string.IsNullOrWhiteSpace(this.Id) || this.Id.Length > 200 || this.Id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':')))
		{
			throw new ArgumentException("The id must be 1–200 letters, digits or -_.:", nameof(Id));
		}

		if (!this.Uri.IsAbsoluteUri || this.Uri.Scheme is not ("http" or "https"))
		{
			throw new ArgumentException("The address must be an absolute http or https address.", nameof(Uri));
		}

		if (this.Kind == TransferKind.Upload && string.IsNullOrEmpty(this.BodyFilePath))
		{
			throw new ArgumentException("An upload needs the file of its body.", nameof(BodyFilePath));
		}

		if (this.Kind == TransferKind.Download && string.IsNullOrEmpty(this.ResponseFilePath))
		{
			throw new ArgumentException("A download needs the file of its response.", nameof(ResponseFilePath));
		}

		if (this.Kind != TransferKind.Upload && (this.Multipart != null || this.Resumable != null))
		{
			throw new ArgumentException("A form and a resumable upload are only for an upload.", nameof(Kind));
		}

		if (this.Resumable != null && (this.Multipart != null || !string.IsNullOrWhiteSpace(this.Method)))
		{
			throw new ArgumentException("A resumable upload has the methods of its protocol, and sends the file alone.", nameof(Resumable));
		}

		ValidateHeaders(this.Headers);
		if (this.ContentType != null && !IsHeaderValue(this.ContentType))
		{
			throw new ArgumentException("The type of the body is not valid.", nameof(ContentType));
		}

		this.Multipart?.Validate();
		this.Resumable?.Validate();
		if (this.Body != null && (this.BodyFilePath != null || this.Kind == TransferKind.Upload))
		{
			throw new ArgumentException("A body in memory is only for a download without body file.", nameof(Body));
		}

		if (this.Body is { Length: > 0 } body && body.Length > MaxDownloadBodySize)
		{
			throw new ArgumentException($"The body of a download is at most {MaxDownloadBodySize} bytes.", nameof(Body));
		}
	}
}
