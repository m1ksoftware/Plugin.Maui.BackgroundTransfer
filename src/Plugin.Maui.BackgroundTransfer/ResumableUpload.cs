// --------------------------------------------------------------------------------------------------------------------
// File:        ResumableUpload.cs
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

namespace Plugin.Maui.BackgroundTransfer;

/// <summary>
/// Sends an upload with the tus protocol (<see href="https://tus.io"/>, version 1.0.0 with the creation extension): after
/// an interruption it goes on from the bytes the server has, instead of starting again
/// (<see cref="TransferRequest.Resumable"/>).
/// </summary>
/// <remarks>
/// <para>
/// The server must support it (e.g. tusd, tusdotnet, Cloudflare Stream, Supabase Storage). The address of the request is
/// the one where uploads are created; the server gives each upload an address of its own
/// (<see cref="TransferResult.UploadUri"/>), which receives the headers of the request too.
/// </para>
/// <para>
/// It can always be sent again: the server tells what it has, nothing is done twice.
/// </para>
/// </remarks>
public sealed record ResumableUpload
{
	/// <summary>
	/// Gets or sets the bytes sent with each request; <see langword="null"/> (default) for all those left. Set it only for
	/// a server or a proxy with a limit on the size of a request: on iOS each part is started by the app, that the system
	/// wakes up for a short time and not at once, so many parts are much slower in the background.
	/// </summary>
	public long? ChunkSize { get; init; }

	/// <summary>
	/// Gets or sets what the server is told of the file (<c>Upload-Metadata</c>). <c>filename</c> (the name of
	/// <see cref="TransferRequest.BodyFilePath"/>) and <c>filetype</c> (<see cref="TransferRequest.ContentType"/>, when set)
	/// are added when missing.
	/// </summary>
	public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();

	/// <summary>
	/// Checks the values.
	/// </summary>
	/// <exception cref="ArgumentException">A value is not valid.</exception>
	internal void Validate()
	{
		if (this.ChunkSize <= 0)
		{
			throw new ArgumentException("The size of the parts must be positive.", nameof(TransferRequest.Resumable));
		}

		if (this.Metadata.Keys.Any(k => string.IsNullOrEmpty(k) || k.Any(c => c is <= ' ' or ',' or > '~')))
		{
			throw new ArgumentException("The names of the metadata are ASCII, without spaces nor commas.", nameof(TransferRequest.Resumable));
		}
	}
}
