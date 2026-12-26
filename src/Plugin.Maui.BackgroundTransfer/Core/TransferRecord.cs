// --------------------------------------------------------------------------------------------------------------------
// File:        TransferRecord.cs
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

using System.Text.Json.Serialization;

namespace Plugin.Maui.BackgroundTransfer.Core;

/// <summary>
/// A transfer as the library keeps it on file: the request (paths relative to the folders of the app) and its state.
/// </summary>
internal sealed class TransferRecord
{
	/// <summary>
	/// Gets or sets the request.
	/// </summary>
	public required StoredRequest Request { get; set; }

	/// <summary>
	/// Gets or sets the state.
	/// </summary>
	public TransferState State { get; set; }

	/// <summary>
	/// Gets or sets the order of enqueueing.
	/// </summary>
	public long Sequence { get; set; }

	/// <summary>
	/// Gets or sets the bytes moved in the attempt in progress or last.
	/// </summary>
	public long BytesTransferred { get; set; }

	/// <summary>
	/// Gets or sets the bytes to move, when known.
	/// </summary>
	public long? TotalBytes { get; set; }

	/// <summary>
	/// Gets or sets the attempts started.
	/// </summary>
	public int Attempt { get; set; }

	/// <summary>
	/// Gets or sets when the app enqueued the transfer.
	/// </summary>
	public DateTimeOffset CreatedAt { get; set; }

	/// <summary>
	/// Gets or sets when the first attempt started (the time of the retries runs from here).
	/// </summary>
	public DateTimeOffset? FirstStartedAt { get; set; }

	/// <summary>
	/// Gets or sets when the wait for the network in progress started: its time (the one of the retries) runs from here.
	/// </summary>
	public DateTimeOffset? WaitingSince { get; set; }

	/// <summary>
	/// Gets or sets when the next attempt may start.
	/// </summary>
	public DateTimeOffset? NextAttemptAt { get; set; }

	/// <summary>
	/// Gets or sets the last error.
	/// </summary>
	public TransferError? Error { get; set; }

	/// <summary>
	/// Gets or sets the status of the last response.
	/// </summary>
	public int? StatusCode { get; set; }

	/// <summary>
	/// Gets or sets the file of the last response (saved form), when there is one.
	/// </summary>
	public string? ResponseFile { get; set; }

	/// <summary>
	/// Gets or sets when the transfer ended.
	/// </summary>
	public DateTimeOffset? FinishedAt { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether the app was told how it ended.
	/// </summary>
	public bool Delivered { get; set; }

	/// <summary>
	/// Gets or sets the times the outcome was handed to the app (a handler that fails is called again, a few times).
	/// </summary>
	public int DeliveryAttempts { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether the whole request of the attempt in progress reached the network: a stop
	/// of the system or of the process after it does not send it again blindly.
	/// </summary>
	public bool RequestSent { get; set; }

	/// <summary>
	/// Gets or sets when the attempt in progress or last started.
	/// </summary>
	public DateTimeOffset? AttemptStartedAt { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether the server refused the transfer with 401 and the app has to renew its
	/// authorization before the next attempt.
	/// </summary>
	public bool NeedsAuthorization { get; set; }

	/// <summary>
	/// Gets or sets the renewals of the authorization made.
	/// </summary>
	public int AuthorizationRenewals { get; set; }

	/// <summary>
	/// Gets or sets the times in a row the app could not renew the authorization (it threw).
	/// </summary>
	public int AuthorizationFailures { get; set; }

	/// <summary>
	/// Gets or sets the address the server gave to a resumable upload, once created.
	/// </summary>
	public string? UploadUri { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether the last bytes of a resumable upload were sent (<see cref="UploadPoint.Sent"/>).
	/// </summary>
	public bool UploadSent { get; set; }

	/// <summary>
	/// Gets the id of the transfer.
	/// </summary>
	[JsonIgnore]
	public string Id => this.Request.Id;

	/// <summary>
	/// Gets or sets the request with the paths of the device, built once (the queue is read at every change), or
	/// <see langword="null"/> to build it again.
	/// </summary>
	[JsonIgnore]
	public TransferRequest? DeviceRequest { get; set; }

	/// <summary>
	/// Gets or sets the files of the library for the transfer, computed once.
	/// </summary>
	[JsonIgnore]
	public TransferFiles? Files { get; set; }
}

/// <summary>
/// The files of a transfer, on the device.
/// </summary>
/// <param name="Response">The file that receives the response: the one of the app, or one of the library.</param>
/// <param name="Work">The file for a body the library writes before sending it (iOS).</param>
/// <param name="Resume">The file with the data of the system to resume a download (iOS): it holds the headers, so it is with
/// the records, not next to the file of the app.</param>
internal sealed record TransferFiles(string Response, string Work, string Resume);

/// <summary>
/// A <see cref="TransferRequest"/> as saved on file.
/// </summary>
internal sealed class StoredRequest
{
	/// <summary>
	/// Gets or sets the id.
	/// </summary>
	public required string Id { get; set; }

	/// <summary>
	/// Gets or sets the kind.
	/// </summary>
	public TransferKind Kind { get; set; }

	/// <summary>
	/// Gets or sets the address.
	/// </summary>
	public required string Uri { get; set; }

	/// <summary>
	/// Gets or sets the method given, or <see langword="null"/>.
	/// </summary>
	public string? Method { get; set; }

	/// <summary>
	/// Gets or sets the headers.
	/// </summary>
	public Dictionary<string, string> Headers { get; set; } = [];

	/// <summary>
	/// Gets or sets the type of the body.
	/// </summary>
	public string? ContentType { get; set; }

	/// <summary>
	/// Gets or sets the file of the body (saved form).
	/// </summary>
	public string? BodyFile { get; set; }

	/// <summary>
	/// Gets or sets the form around the file, or <see langword="null"/>.
	/// </summary>
	public MultipartForm? Multipart { get; set; }

	/// <summary>
	/// Gets or sets the resumable upload asked, or <see langword="null"/>.
	/// </summary>
	public ResumableUpload? Resumable { get; set; }

	/// <summary>
	/// Gets or sets the body in memory.
	/// </summary>
	public byte[]? Body { get; set; }

	/// <summary>
	/// Gets or sets the file of the response asked by the app (saved form).
	/// </summary>
	public string? ResponseFile { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether a metered network may be used.
	/// </summary>
	public bool AllowMeteredNetwork { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether a download goes on from the bytes received.
	/// </summary>
	public bool ResumeDownload { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether the response may come compressed.
	/// </summary>
	public bool AcceptCompressedResponse { get; set; }

	/// <summary>
	/// Gets or sets whether the request can be sent again, or <see langword="null"/> to tell it from the method.
	/// </summary>
	public bool? Idempotent { get; set; }

	/// <summary>
	/// Gets or sets the retries asked, or <see langword="null"/> for the default.
	/// </summary>
	public StoredRetryPolicy? RetryPolicy { get; set; }

	/// <summary>
	/// Gets or sets the title.
	/// </summary>
	public string? Title { get; set; }

	/// <summary>
	/// Gets or sets the data of the app.
	/// </summary>
	public Dictionary<string, string> Metadata { get; set; } = [];

	/// <summary>
	/// Saves a request.
	/// </summary>
	/// <param name="request">The request.</param>
	/// <param name="roots">The folders of the app.</param>
	/// <returns>The request to save.</returns>
	public static StoredRequest From(TransferRequest request, PathRoots roots) => new()
	{
		Id = request.Id,
		Kind = request.Kind,
		Uri = request.Uri.AbsoluteUri,
		Method = request.Method,
		Headers = new(request.Headers),
		ContentType = request.ContentType,
		BodyFile = roots.ToStored(request.BodyFilePath),
		Multipart = request.Multipart == null ? null : request.Multipart with { Fields = new Dictionary<string, string>(request.Multipart.Fields) },
		Resumable = request.Resumable == null ? null : request.Resumable with { Metadata = new Dictionary<string, string>(request.Resumable.Metadata) },
		Body = request.Body?.ToArray(),
		ResponseFile = roots.ToStored(request.ResponseFilePath),
		AllowMeteredNetwork = request.AllowMeteredNetwork,
		ResumeDownload = request.ResumeDownload,
		AcceptCompressedResponse = request.AcceptCompressedResponse,
		Idempotent = request.Idempotent,
		RetryPolicy = request.RetryPolicy == null ? null : StoredRetryPolicy.From(request.RetryPolicy),
		Title = request.Title,
		Metadata = new(request.Metadata),
	};

	/// <summary>
	/// Gives the request saved, with the paths of the device.
	/// </summary>
	/// <param name="roots">The folders of the app.</param>
	/// <returns>The request.</returns>
	public TransferRequest ToRequest(PathRoots roots) => new(this.Id, this.Kind, new Uri(this.Uri))
	{
		Method = this.Method,
		Headers = this.Headers,
		ContentType = this.ContentType,
		BodyFilePath = roots.FromStored(this.BodyFile),
		Multipart = this.Multipart,
		Resumable = this.Resumable,
		Body = this.Body,
		ResponseFilePath = roots.FromStored(this.ResponseFile),
		AllowMeteredNetwork = this.AllowMeteredNetwork,
		ResumeDownload = this.ResumeDownload,
		AcceptCompressedResponse = this.AcceptCompressedResponse,
		Idempotent = this.Idempotent,
		RetryPolicy = this.RetryPolicy?.ToPolicy(),
		Title = this.Title,
		Metadata = this.Metadata,
	};
}

/// <summary>
/// A <see cref="TransferRetryPolicy"/> as saved on file.
/// </summary>
internal sealed class StoredRetryPolicy
{
	/// <summary>
	/// Gets or sets the time of the retries.
	/// </summary>
	public TimeSpan MaxRetryDuration { get; set; }

	/// <summary>
	/// Gets or sets the attempts at most.
	/// </summary>
	public int MaxAttempts { get; set; }

	/// <summary>
	/// Gets or sets the first pause.
	/// </summary>
	public TimeSpan InitialDelay { get; set; }

	/// <summary>
	/// Gets or sets the longest pause.
	/// </summary>
	public TimeSpan MaxDelay { get; set; }

	/// <summary>
	/// Gets or sets how much each pause grows.
	/// </summary>
	public double BackoffFactor { get; set; }

	/// <summary>
	/// Gets or sets the statuses retried.
	/// </summary>
	public int[] RetryableStatusCodes { get; set; } = [];

	/// <summary>
	/// Gets or sets a value indicating whether a request sent entirely is retried.
	/// </summary>
	public bool RetryWhenRequestSent { get; set; }

	/// <summary>
	/// Saves a policy.
	/// </summary>
	/// <param name="policy">The policy.</param>
	/// <returns>The policy to save.</returns>
	public static StoredRetryPolicy From(TransferRetryPolicy policy) => new()
	{
		MaxRetryDuration = policy.MaxRetryDuration,
		MaxAttempts = policy.MaxAttempts,
		InitialDelay = policy.InitialDelay,
		MaxDelay = policy.MaxDelay,
		BackoffFactor = policy.BackoffFactor,
		RetryableStatusCodes = [.. policy.RetryableStatusCodes],
		RetryWhenRequestSent = policy.RetryWhenRequestSent,
	};

	/// <summary>
	/// Gives the policy saved.
	/// </summary>
	/// <returns>The policy.</returns>
	public TransferRetryPolicy ToPolicy() => new()
	{
		MaxRetryDuration = this.MaxRetryDuration,
		MaxAttempts = this.MaxAttempts,
		InitialDelay = this.InitialDelay,
		MaxDelay = this.MaxDelay,
		BackoffFactor = this.BackoffFactor,
		RetryableStatusCodes = new HashSet<int>(this.RetryableStatusCodes),
		RetryWhenRequestSent = this.RetryWhenRequestSent,
	};
}

/// <summary>
/// The serialization of the records, generated at build time (no reflection: safe with trimming and AOT on iOS).
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = false, UseStringEnumConverter = true)]
[JsonSerializable(typeof(TransferRecord))]
internal sealed partial class TransferJsonContext : JsonSerializerContext
{
}
