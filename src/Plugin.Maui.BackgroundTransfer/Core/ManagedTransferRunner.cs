// --------------------------------------------------------------------------------------------------------------------
// File:        ManagedTransferRunner.cs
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

using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Plugin.Maui.BackgroundTransfer.Core;

/// <summary>
/// Moves the bytes of an attempt with <see cref="HttpClient"/>: the body read from its file and the response written on
/// a file, both in blocks (the memory does not grow with the size), with the timeouts of inactivity and of response, the
/// resume of downloads and the errors told by kind.
/// </summary>
internal sealed class ManagedTransferRunner
{
	/// <summary>
	/// The size of the blocks read and written.
	/// </summary>
	private const int BufferSize = 81920;

	/// <summary>
	/// The size from which a body waits for the server to accept its headers (<c>Expect: 100-continue</c>): a refusal (an
	/// expired token, a file too large) is seen before the bytes are sent, not as a connection cut while sending them.
	/// </summary>
	private const long ExpectContinueSize = 1024 * 1024;

	/// <summary>
	/// The end of the name of the file, next to the part of a download, with the validator of the file on the server
	/// (ETag or Last-Modified) for <c>If-Range</c>.
	/// </summary>
	private const string ValidatorSuffix = ".validator";

	/// <summary>
	/// The client.
	/// </summary>
	private readonly HttpMessageInvoker client;

	/// <summary>
	/// The options.
	/// </summary>
	private readonly BackgroundTransferOptions options;

	/// <summary>
	/// The clock.
	/// </summary>
	private readonly TimeProvider time;

	/// <summary>
	/// Initializes a new instance of the <see cref="ManagedTransferRunner"/> class.
	/// </summary>
	/// <param name="client">The client, or <see langword="null"/> for one of the library.</param>
	/// <param name="options">The options.</param>
	/// <param name="time">The clock.</param>
	public ManagedTransferRunner(HttpMessageInvoker? client, BackgroundTransferOptions options, TimeProvider time)
	{
		this.options = options;
		this.time = time;
		this.client = client ?? new HttpMessageInvoker(CreateHandler(options));
	}

	/// <summary>
	/// The phase of an attempt, for its timeout.
	/// </summary>
	private enum Phase
	{
		/// <summary>
		/// Opening the connection and sending the request.
		/// </summary>
		Sending,

		/// <summary>
		/// The request sent, waiting for the answer.
		/// </summary>
		Waiting,

		/// <summary>
		/// Receiving the response.
		/// </summary>
		Receiving,
	}

	/// <summary>
	/// What follows a request whose answer does not end the attempt.
	/// </summary>
	private enum Next
	{
		/// <summary>
		/// Nothing: the attempt ended, or a resumable upload has its next request.
		/// </summary>
		None,

		/// <summary>
		/// The range of a resume cannot be used (416, or other bytes; nothing was received): again from zero.
		/// </summary>
		FromZero,

		/// <summary>
		/// The server gave fewer bytes than the range asked, as it may: the rest is asked.
		/// </summary>
		GoOn,
	}

	/// <summary>
	/// Makes an attempt.
	/// </summary>
	/// <param name="request">The request, with the paths of the device.</param>
	/// <param name="responseFile">The file that receives the response.</param>
	/// <param name="progress">Told the bytes moved and the total, when known.</param>
	/// <param name="cancellationToken">Stops the attempt (pause, cancel, system); then it throws.</param>
	/// <param name="requestSent">Told once the whole body was written to the connection, or <see langword="null"/>.</param>
	/// <param name="upload">Where a resumable upload is, or <see langword="null"/> when not created yet.</param>
	/// <param name="uploadChanged">Told where a resumable upload is, to keep it, or <see langword="null"/>.</param>
	/// <returns>How the attempt ended.</returns>
	/// <exception cref="OperationCanceledException">Stopped by <paramref name="cancellationToken"/>.</exception>
	public async Task<TransferOutcome> RunAsync(TransferRequest request, string responseFile, Action<long, long?> progress, CancellationToken cancellationToken, Action? requestSent = null, UploadPoint? upload = null, Action<UploadPoint>? uploadChanged = null)
	{
		string partial = responseFile + ".part";
		if (request.Resumable != null)
		{
			return await this.RunResumableAsync(request, responseFile, partial, progress, requestSent, upload ?? new(null, false), uploadChanged ?? (_ => { }), cancellationToken).ConfigureAwait(false);
		}

		while (true)
		{
			// It ends: from zero there is no range to refuse, and each part of a range has some bytes
			cancellationToken.ThrowIfCancellationRequested();
			(TransferOutcome? outcome, Next next) = await this.SendAsync(request, responseFile, partial, progress, requestSent, cancellationToken).ConfigureAwait(false);
			if (outcome != null)
			{
				return outcome;
			}

			if (next == Next.FromZero)
			{
				// The part kept does not fit the file on the server anymore
				TransferStore.TryDelete(partial);
				TransferStore.TryDelete(partial + ValidatorSuffix);
			}
		}
	}

	/// <summary>
	/// Creates the handler of the client: the one of the library, changed by the app when it wants
	/// (<see cref="BackgroundTransferOptions.ConfigureHttpHandler"/>).
	/// </summary>
	/// <param name="options">The options.</param>
	/// <returns>The handler.</returns>
	private static HttpMessageHandler CreateHandler(BackgroundTransferOptions options)
	{
		var handler = new SocketsHttpHandler
		{
			ConnectTimeout = options.ConnectTimeout,
			PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
			AutomaticDecompression = DecompressionMethods.None,
			AllowAutoRedirect = true,

			// The transfers are independent: a cookie of one (perhaps of the user before) does not go with the others
			UseCookies = false,
		};
		return options.ConfigureHttpHandler == null
			? handler
			: options.ConfigureHttpHandler(handler) ?? throw new InvalidOperationException($"{nameof(BackgroundTransferOptions.ConfigureHttpHandler)} gave no handler.");
	}

	/// <summary>
	/// Tells an error by kind.
	/// </summary>
	/// <param name="exception">The error.</param>
	/// <param name="watch">The watchdog of the attempt.</param>
	/// <returns>The error.</returns>
	private static TransferError Classify(Exception exception, Watchdog watch)
	{
		// Without a body nothing can be done twice by the server before it answers: such requests count as not sent
		bool sent = watch.RequestSent;
		if (watch.TimedOut is Phase timedOut)
		{
			return new(timedOut == Phase.Waiting ? TransferErrorKind.ResponseTimeout : TransferErrorKind.IdleTimeout, $"No progress within the timeout ({timedOut}).", null, sent);
		}

		Exception? inner = exception;
		while (inner != null)
		{
			switch (inner)
			{
				case SocketException socket:
					return new(KindOf(socket.SocketErrorCode, watch.CurrentPhase), socket.Message, null, sent);
				case AuthenticationException authentication:
					return new(TransferErrorKind.SecureConnectionFailed, authentication.Message, null, false);
				case TimeoutException:
					return new(TransferErrorKind.ConnectTimeout, inner.Message, null, false);
			}

			inner = inner.InnerException;
		}

		if (exception is HttpRequestException http)
		{
			TransferErrorKind kind = http.HttpRequestError switch
			{
				HttpRequestError.NameResolutionError => TransferErrorKind.HostUnreachable,
				HttpRequestError.ConnectionError => watch.CurrentPhase == Phase.Sending && watch.BytesSent == 0 ? TransferErrorKind.HostUnreachable : TransferErrorKind.ConnectionLost,
				HttpRequestError.SecureConnectionError => TransferErrorKind.SecureConnectionFailed,
				HttpRequestError.ResponseEnded or HttpRequestError.HttpProtocolError => TransferErrorKind.ConnectionLost,
				_ => TransferErrorKind.Unknown,
			};
			return new(kind, http.Message, null, sent);
		}

		return exception switch
		{
			IOException => new(TransferErrorKind.ConnectionLost, exception.Message, null, sent),
			OperationCanceledException => new(TransferErrorKind.ConnectTimeout, exception.Message, null, false),
			_ => new(TransferErrorKind.Unknown, exception.Message, null, sent),
		};
	}

	/// <summary>
	/// Tells an error of the sockets by kind.
	/// </summary>
	/// <param name="error">The error of the socket.</param>
	/// <param name="phase">The phase of the attempt.</param>
	/// <returns>The kind.</returns>
	private static TransferErrorKind KindOf(SocketError error, Phase phase) => error switch
	{
		SocketError.NetworkDown or SocketError.NetworkUnreachable => TransferErrorKind.NoNetwork,
		SocketError.HostNotFound or SocketError.HostUnreachable or SocketError.HostDown or SocketError.ConnectionRefused
			or SocketError.NoData or SocketError.TryAgain => TransferErrorKind.HostUnreachable,
		SocketError.TimedOut => phase == Phase.Sending ? TransferErrorKind.ConnectTimeout : TransferErrorKind.IdleTimeout,
		_ => TransferErrorKind.ConnectionLost,
	};

	/// <summary>
	/// Gives a header of a response.
	/// </summary>
	/// <param name="response">The response.</param>
	/// <param name="name">The name.</param>
	/// <returns>The value, or <see langword="null"/>.</returns>
	private static string? HeaderOf(HttpResponseMessage response, string name) => response.Headers.TryGetValues(name, out IEnumerable<string>? values) ? values.FirstOrDefault() : null;

	/// <summary>
	/// Reads the validator kept next to a part.
	/// </summary>
	/// <param name="file">The file of the validator.</param>
	/// <returns>The validator, or <see langword="null"/> when missing.</returns>
	private static string? ReadValidator(string file)
	{
		try
		{
			string? text = File.Exists(file) ? File.ReadAllText(file).Trim() : null;
			return string.IsNullOrEmpty(text) ? null : text;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	/// <summary>
	/// Keeps the validator of a response for the resume of its part: a strong ETag, or Last-Modified; none deletes it (the
	/// part is then not resumed). A compressed response has none: its part is decompressed, a range counts the compressed
	/// bytes.
	/// </summary>
	/// <param name="response">The response.</param>
	/// <param name="file">The file of the validator.</param>
	private static void KeepValidator(HttpResponseMessage response, string file)
	{
		string? validator = response.Content.Headers.ContentEncoding.Count > 0
			? null
			: response.Headers.ETag is { IsWeak: false } tag
			? tag.Tag
			: response.Content.Headers.LastModified?.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
		try
		{
			if (validator == null)
			{
				TransferStore.TryDelete(file);
			}
			else
			{
				File.WriteAllText(file, validator);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			TransferStore.TryDelete(file);
		}
	}

	/// <summary>
	/// Opens the body, when there is one.
	/// </summary>
	/// <param name="request">The request.</param>
	/// <param name="session">The resumable upload, or <see langword="null"/>.</param>
	/// <param name="contentType">The type of the body, or <see langword="null"/>.</param>
	/// <returns>The body, or <see langword="null"/>.</returns>
	/// <exception cref="IOException">The file is missing or cannot be read.</exception>
	private static Stream? OpenBody(TransferRequest request, ResumableSession? session, out string? contentType)
	{
		contentType = request.ContentType;
		if (session is { Step: not ResumableStep.Send })
		{
			return null;
		}

		if (session != null || request.Multipart != null)
		{
			(Stream body, contentType) = BodyStream.Open(request, session);
			return body;
		}

		return string.IsNullOrEmpty(request.BodyFilePath)
			? request.Body == null ? null : new MemoryStream(request.Body, false)
			: BodyStream.OpenFile(request.BodyFilePath);
	}

	/// <summary>
	/// Builds the message: method, headers, body counted while sent, resume.
	/// </summary>
	/// <param name="message">The message.</param>
	/// <param name="request">The request.</param>
	/// <param name="session">The resumable upload, or <see langword="null"/>.</param>
	/// <param name="body">The body, or <see langword="null"/>.</param>
	/// <param name="contentType">The type of the body, or <see langword="null"/>.</param>
	/// <param name="resumeFrom">The bytes of a download already received.</param>
	/// <param name="validator">The validator of the file for <c>If-Range</c>, when resumed.</param>
	/// <param name="watch">The watchdog of the attempt.</param>
	/// <param name="progress">Told the bytes moved.</param>
	/// <param name="requestSent">Told once the whole body was written, or <see langword="null"/>.</param>
	private void BuildMessage(HttpRequestMessage message, TransferRequest request, ResumableSession? session, Stream? body, string? contentType, long resumeFrom, string? validator, Watchdog watch, Action<long, long?> progress, Action? requestSent)
	{
		if (body != null)
		{
			bool upload = request.Kind == TransferKind.Upload;
			long bodyLength = body.Length;
			long sentBefore = session?.Offset ?? 0;
			long total = session?.Length ?? bodyLength;
			message.Content = new ObservedContent(
				body,
				bodyLength,
				watch.Restart,
				written =>
				{
					watch.Sent(written);
					if (upload)
					{
						progress(sentBefore + watch.BytesSent, total);
					}
				},
				() =>
				{
					// Written to the connection: the wait for the answer starts. The server may have it all, or its end may
					// still be in the buffers of the device: it cannot be told, so it counts as received
					watch.MarkRequestSent();
					watch.Enter(Phase.Waiting);
					session?.MarkSent();
					if (session?.IsLast != false)
					{
						requestSent?.Invoke();
					}
				});
			if (!string.IsNullOrEmpty(contentType))
			{
				message.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
			}
		}
		else
		{
			watch.Enter(Phase.Waiting);
		}

		foreach ((string name, string value) in session?.Headers() ?? request.Headers)
		{
			if (!string.IsNullOrEmpty(contentType) && name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
			{
				// Set above: the one of the request, or of the form with its boundary
				continue;
			}

			if (!message.Headers.TryAddWithoutValidation(name, value))
			{
				message.Content?.Headers.TryAddWithoutValidation(name, value);
			}
		}

		if (request.AcceptCompressedResponse)
		{
			message.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
			message.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("deflate"));
		}

		if (resumeFrom > 0 && validator != null)
		{
			message.Headers.Range = new RangeHeaderValue(resumeFrom, null);
			message.Headers.TryAddWithoutValidation("If-Range", validator);
		}
	}

	/// <summary>
	/// Sends the request once and receives its response.
	/// </summary>
	/// <param name="request">The request.</param>
	/// <param name="responseFile">The file that receives the response.</param>
	/// <param name="partial">The partial file of the response.</param>
	/// <param name="progress">Told the bytes moved.</param>
	/// <param name="requestSent">Told once the whole body was written, or <see langword="null"/>.</param>
	/// <param name="cancellationToken">Stops the attempt.</param>
	/// <param name="session">The resumable upload whose next request is sent, or <see langword="null"/>.</param>
	/// <param name="expect">Whether a large body may wait for the server to accept its headers.</param>
	/// <returns>How it ended, or <see langword="null"/> and what follows.</returns>
	private async Task<(TransferOutcome? Outcome, Next Next)> SendAsync(TransferRequest request, string responseFile, string partial, Action<long, long?> progress, Action? requestSent, CancellationToken cancellationToken, ResumableSession? session = null, bool expect = true)
	{
		var watch = new Watchdog(this.time);
		using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500), this.time);
		Task watching = this.WatchAsync(watch, timer, attempt);

		Stream? body = null;
		try
		{
			using var message = new HttpRequestMessage(new HttpMethod(session?.Method ?? request.EffectiveMethod), session?.Target ?? request.Uri);
			string? contentType;
			try
			{
				body = OpenBody(request, session, out contentType);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
			{
				return (new(null, null, new TransferError(TransferErrorKind.LocalFile, exception.Message)), Next.None);
			}

			// A download goes on from its part only when the server can tell the file did not change (If-Range)
			long resumeFrom = 0;
			string? validator = request.CanResumeDownload && File.Exists(partial) ? ReadValidator(partial + ValidatorSuffix) : null;
			if (validator != null)
			{
				resumeFrom = new FileInfo(partial).Length;
			}

			this.BuildMessage(message, request, session, body, contentType, resumeFrom, validator, watch, progress, requestSent);
			bool expecting = expect && request.Kind == TransferKind.Upload && body?.Length >= ExpectContinueSize;
			if (expecting)
			{
				message.Headers.ExpectContinue = true;
			}

			HttpResponseMessage response;
			try
			{
				response = await this.client.SendAsync(message, attempt.Token).ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
			{
				return (new(null, null, Classify(exception, watch)), Next.None);
			}

			using (response)
			{
				if (expecting && response.StatusCode == HttpStatusCode.ExpectationFailed)
				{
					// A server, or a proxy, that does not know it: the request as it was
					return await this.SendAsync(request, responseFile, partial, progress, requestSent, cancellationToken, session, false).ConfigureAwait(false);
				}

				if (resumeFrom > 0 && (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
					|| (response.StatusCode == HttpStatusCode.PartialContent && (response.Content.Headers.ContentRange?.From != resumeFrom || response.Content.Headers.ContentEncoding.Count > 0))))
				{
					// Refused, or not the bytes that follow the part
					return (null, Next.FromZero);
				}

				watch.Enter(Phase.Receiving);
				if (session != null)
				{
					TransferError? error = session.Answer((int)response.StatusCode, name => HeaderOf(response, name));
					if (error == null && session.Step != ResumableStep.Done)
					{
						return (null, Next.None);
					}

					TransferOutcome? answer = await this.ReceiveAsync(request, response, responseFile, partial, 0, watch, progress, attempt.Token, cancellationToken).ConfigureAwait(false);
					return (error == null || answer == null ? answer : answer with { Error = error }, Next.None);
				}

				TransferOutcome? received = await this.ReceiveAsync(request, response, responseFile, partial, resumeFrom, watch, progress, attempt.Token, cancellationToken).ConfigureAwait(false);
				return (received, received == null ? Next.GoOn : Next.None);
			}
		}
		finally
		{
			if (body != null)
			{
				await body.DisposeAsync().ConfigureAwait(false);
			}

			await attempt.CancelAsync().ConfigureAwait(false);
			timer.Dispose();
			try
			{
				await watching.ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				// The watchdog stops with the attempt
			}
		}
	}

	/// <summary>
	/// Makes an attempt of a resumable upload: its requests, one after the other, until the server has the whole file.
	/// </summary>
	/// <param name="request">The request.</param>
	/// <param name="responseFile">The file that receives the last response.</param>
	/// <param name="partial">The partial file of the response.</param>
	/// <param name="progress">Told the bytes the server has or is receiving.</param>
	/// <param name="requestSent">Told once the end of the file was written, or <see langword="null"/>.</param>
	/// <param name="upload">Where the upload is.</param>
	/// <param name="uploadChanged">Told where the upload is, to keep it.</param>
	/// <param name="cancellationToken">Stops the attempt.</param>
	/// <returns>How the attempt ended.</returns>
	private async Task<TransferOutcome> RunResumableAsync(TransferRequest request, string responseFile, string partial, Action<long, long?> progress, Action? requestSent, UploadPoint upload, Action<UploadPoint> uploadChanged, CancellationToken cancellationToken)
	{
		ResumableSession session;
		try
		{
			session = new ResumableSession(request, upload, uploadChanged);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return new(null, null, new TransferError(TransferErrorKind.LocalFile, exception.Message));
		}

		while (true)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (session.Step == ResumableStep.Send)
			{
				progress(session.Offset, session.Length);
			}

			(TransferOutcome? outcome, _) = await this.SendAsync(request, responseFile, partial, progress, requestSent, cancellationToken, session).ConfigureAwait(false);
			if (outcome != null)
			{
				return outcome;
			}
		}
	}

	/// <summary>
	/// Receives the response on its file: on a partial file first, moved to the response file at the end.
	/// </summary>
	/// <param name="request">The request.</param>
	/// <param name="response">The response.</param>
	/// <param name="responseFile">The file that receives the response.</param>
	/// <param name="partial">The partial file.</param>
	/// <param name="resumeFrom">The bytes of a download already received.</param>
	/// <param name="watch">The watchdog of the attempt.</param>
	/// <param name="progress">Told the bytes moved.</param>
	/// <param name="token">Stops the attempt.</param>
	/// <param name="caller">The token of the caller (a stop of the caller is thrown, not reported).</param>
	/// <returns>How the attempt ended, or <see langword="null"/> when the server gave a part of the range asked: the
	/// partial file has it, and the rest has to be asked.</returns>
	private async Task<TransferOutcome?> ReceiveAsync(
		TransferRequest request,
		HttpResponseMessage response,
		string responseFile,
		string partial,
		long resumeFrom,
		Watchdog watch,
		Action<long, long?> progress,
		CancellationToken token,
		CancellationToken caller)
	{
		bool download = request.Kind == TransferKind.Download;
		int status = (int)response.StatusCode;
		bool success = status is >= 200 and < 300;
		bool resumable = request.CanResumeDownload;

		// The body of an error goes on a file of its own: the part of a download stays for the next attempt
		string target = resumable && !success ? responseFile + ".error.part" : partial;
		bool append = success && resumeFrom > 0 && response.StatusCode == HttpStatusCode.PartialContent;
		long start = append ? resumeFrom : 0;
		long? length = response.Content.Headers.ContentLength;
		long? whole = append ? response.Content.Headers.ContentRange?.Length : null;
		long? total = whole ?? (length is long l ? l + start : null);
		long received = start;
		FileStream file;
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
			file = new FileStream(target, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous);
			if (resumable && success && !append)
			{
				KeepValidator(response, partial + ValidatorSuffix);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return new((int)response.StatusCode, null, new TransferError(TransferErrorKind.LocalFile, exception.Message, (int)response.StatusCode, true));
		}

		try
		{
			await using (file.ConfigureAwait(false))
			{
				Stream network = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
				var counting = new CountingStream(network, read =>
				{
					received += read;
					watch.Received(read);
					if (download)
					{
						progress(received, total);
					}
				});
				Stream content = response.Content.Headers.ContentEncoding.LastOrDefault()?.ToLowerInvariant() switch
				{
					"gzip" => new GZipStream(counting, CompressionMode.Decompress),
					"deflate" => new ZLibStream(counting, CompressionMode.Decompress),
					_ => counting,
				};
				await using (content.ConfigureAwait(false))
				{
					byte[] buffer = new byte[BufferSize];
					int read;
					while ((read = await content.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
					{
						try
						{
							await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
						}
						catch (IOException exception)
						{
							return new((int)response.StatusCode, null, new TransferError(TransferErrorKind.LocalFile, exception.Message, (int)response.StatusCode, true));
						}
					}
				}
			}
		}
		catch (Exception exception) when (exception is not OperationCanceledException || !caller.IsCancellationRequested)
		{
			if (!resumable || target != partial)
			{
				TransferStore.TryDelete(target);
			}

			TransferError error = Classify(exception, watch) with { StatusCode = status, RequestFullySent = true };
			return new(status, null, error);
		}

		if (received < whole)
		{
			return received > start ? null : new(status, null, new TransferError(TransferErrorKind.ConnectionLost, "The server gave no bytes of the range asked.", status, true));
		}

		// The error of a download does not take the place of the file of the app (e.g. a good copy it had)
		if (download && !success)
		{
			responseFile += TransferStore.ErrorSuffix;
		}

		try
		{
			File.Move(target, responseFile, true);
			if (target == partial)
			{
				TransferStore.TryDelete(partial + ValidatorSuffix);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return new(status, null, new TransferError(TransferErrorKind.LocalFile, exception.Message, status, true));
		}

		return success
			? new(status, responseFile, null)
			: new(status, responseFile, new TransferError(TransferErrorKind.HttpStatus, $"The server answered {status} {response.ReasonPhrase}.", status, true));
	}

	/// <summary>
	/// Stops an attempt that does not move within its timeout.
	/// </summary>
	/// <param name="watch">The watchdog.</param>
	/// <param name="timer">The timer of the checks.</param>
	/// <param name="attempt">Stops the attempt.</param>
	/// <returns>A task that completes when the attempt ends.</returns>
	private async Task WatchAsync(Watchdog watch, PeriodicTimer timer, CancellationTokenSource attempt)
	{
		while (await timer.WaitForNextTickAsync(attempt.Token).ConfigureAwait(false))
		{
			TimeSpan limit = watch.CurrentPhase == Phase.Waiting ? this.options.ResponseTimeout : this.options.IdleTimeout;
			if (watch.Idle > limit)
			{
				watch.TimedOut = watch.CurrentPhase;
				await attempt.CancelAsync().ConfigureAwait(false);
				return;
			}
		}
	}

	/// <summary>
	/// The activity of an attempt: phase, bytes, last movement.
	/// </summary>
	/// <param name="time">The clock.</param>
	private sealed class Watchdog(TimeProvider time)
	{
		/// <summary>
		/// The time of the last movement.
		/// </summary>
		private long lastActivity = time.GetTimestamp();

		/// <summary>
		/// The bytes sent.
		/// </summary>
		private long bytesSent;

		/// <summary>
		/// Whether the whole body was written.
		/// </summary>
		private bool requestSent;

		/// <summary>
		/// Gets the phase.
		/// </summary>
		public Phase CurrentPhase { get; private set; }

		/// <summary>
		/// Gets or sets the phase whose timeout passed, or <see langword="null"/>.
		/// </summary>
		public Phase? TimedOut { get; set; }

		/// <summary>
		/// Gets the bytes sent.
		/// </summary>
		public long BytesSent => Interlocked.Read(ref this.bytesSent);

		/// <summary>
		/// Gets a value indicating whether the whole body was written to the connection.
		/// </summary>
		public bool RequestSent => Volatile.Read(ref this.requestSent);

		/// <summary>
		/// Gets the time since the last movement.
		/// </summary>
		public TimeSpan Idle => time.GetElapsedTime(Interlocked.Read(ref this.lastActivity));

		/// <summary>
		/// Enters a phase.
		/// </summary>
		/// <param name="phase">The phase.</param>
		public void Enter(Phase phase)
		{
			if (phase > this.CurrentPhase)
			{
				this.CurrentPhase = phase;
				this.Touch();
			}
		}

		/// <summary>
		/// The body starts, or starts again (redirect): the bytes sent before do not count.
		/// </summary>
		public void Restart()
		{
			Interlocked.Exchange(ref this.bytesSent, 0);
			Volatile.Write(ref this.requestSent, false);
			this.CurrentPhase = Phase.Sending;
			this.Touch();
		}

		/// <summary>
		/// Bytes sent.
		/// </summary>
		/// <param name="count">The bytes.</param>
		public void Sent(int count)
		{
			Interlocked.Add(ref this.bytesSent, count);
			this.Touch();
		}

		/// <summary>
		/// The whole body was written to the connection.
		/// </summary>
		public void MarkRequestSent() => Volatile.Write(ref this.requestSent, true);

		/// <summary>
		/// Bytes received.
		/// </summary>
		/// <param name="count">The bytes.</param>
		public void Received(int count) => this.Touch();

		/// <summary>
		/// Marks a movement.
		/// </summary>
		private void Touch() => Interlocked.Exchange(ref this.lastActivity, time.GetTimestamp());
	}

	/// <summary>
	/// The body of a request, read in blocks from its stream and written to the connection, telling the bytes written and
	/// when the whole body was written (and flushed).
	/// </summary>
	/// <param name="source">The stream of the body (disposed with the content).</param>
	/// <param name="bodyLength">The length of the body.</param>
	/// <param name="started">Told when the body starts (again, after a redirect).</param>
	/// <param name="written">Told the bytes of each write.</param>
	/// <param name="completed">Told once the whole body was written.</param>
	private sealed class ObservedContent(Stream source, long bodyLength, Action started, Action<int> written, Action completed) : HttpContent
	{
		/// <summary>
		/// Writes the body to the connection.
		/// </summary>
		/// <param name="stream">The stream of the connection.</param>
		/// <param name="context">The transport.</param>
		/// <param name="cancellationToken">Stops writing.</param>
		/// <returns>A task that completes when written.</returns>
		protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
		{
			// Sent again from its start when the server redirects the request with its body (307, 308)
			if (source.CanSeek)
			{
				source.Position = 0;
			}

			started();
			byte[] buffer = new byte[BufferSize];
			long total = 0;
			int read;
			while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
			{
				await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
				total += read;
				written(read);
			}

			await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
			if (total >= bodyLength)
			{
				completed();
			}
		}

		/// <summary>
		/// Writes the body to the connection.
		/// </summary>
		/// <param name="stream">The stream of the connection.</param>
		/// <param name="context">The transport.</param>
		/// <returns>A task that completes when written.</returns>
		protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => this.SerializeToStreamAsync(stream, context, CancellationToken.None);

		/// <summary>
		/// Gives the length of the body.
		/// </summary>
		/// <param name="length">The length.</param>
		/// <returns><see langword="true"/>: it is known.</returns>
		protected override bool TryComputeLength(out long length)
		{
			length = bodyLength;
			return true;
		}

		/// <summary>
		/// Releases the stream of the body.
		/// </summary>
		/// <param name="disposing">Whether called by <see cref="HttpContent.Dispose()"/>.</param>
		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				source.Dispose();
			}

			base.Dispose(disposing);
		}
	}

	/// <summary>
	/// A stream read in blocks that tells the bytes read.
	/// </summary>
	/// <param name="inner">The stream.</param>
	/// <param name="read">Told the bytes of each read.</param>
	private sealed class CountingStream(Stream inner, Action<int> read) : Stream
	{
		/// <summary>
		/// Gets a value indicating whether it reads: yes.
		/// </summary>
		public override bool CanRead => true;

		/// <summary>
		/// Gets a value indicating whether it seeks: no (the body is read once per attempt).
		/// </summary>
		public override bool CanSeek => false;

		/// <summary>
		/// Gets a value indicating whether it writes: no.
		/// </summary>
		public override bool CanWrite => false;

		/// <summary>
		/// Gets the length: not supported.
		/// </summary>
		public override long Length => throw new NotSupportedException();

		/// <summary>
		/// Gets or sets the position: not supported.
		/// </summary>
		public override long Position
		{
			get => throw new NotSupportedException();
			set => throw new NotSupportedException();
		}

		/// <summary>
		/// Does nothing.
		/// </summary>
		public override void Flush()
		{
		}

		/// <summary>
		/// Reads bytes.
		/// </summary>
		/// <param name="buffer">The buffer.</param>
		/// <param name="offset">Where in it.</param>
		/// <param name="count">How many at most.</param>
		/// <returns>The bytes read.</returns>
		public override int Read(byte[] buffer, int offset, int count)
		{
			int n = inner.Read(buffer, offset, count);
			read(n);
			return n;
		}

		/// <summary>
		/// Reads bytes.
		/// </summary>
		/// <param name="buffer">The buffer.</param>
		/// <param name="cancellationToken">Stops reading.</param>
		/// <returns>The bytes read.</returns>
		public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
		{
			int n = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
			read(n);
			return n;
		}

		/// <summary>
		/// Reads bytes.
		/// </summary>
		/// <param name="buffer">The buffer.</param>
		/// <param name="offset">Where in it.</param>
		/// <param name="count">How many at most.</param>
		/// <param name="cancellationToken">Stops reading.</param>
		/// <returns>The bytes read.</returns>
		public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
			=> this.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

		/// <summary>
		/// Seeks: not supported.
		/// </summary>
		/// <param name="offset">The offset.</param>
		/// <param name="origin">The origin.</param>
		/// <returns>Nothing.</returns>
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

		/// <summary>
		/// Sets the length: not supported.
		/// </summary>
		/// <param name="value">The length.</param>
		public override void SetLength(long value) => throw new NotSupportedException();

		/// <summary>
		/// Writes: not supported.
		/// </summary>
		/// <param name="buffer">The buffer.</param>
		/// <param name="offset">Where in it.</param>
		/// <param name="count">How many.</param>
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

		/// <summary>
		/// Releases the stream wrapped.
		/// </summary>
		/// <param name="disposing">Whether called by <see cref="Stream.Dispose()"/>.</param>
		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				inner.Dispose();
			}

			base.Dispose(disposing);
		}
	}
}
