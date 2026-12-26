// --------------------------------------------------------------------------------------------------------------------
// File:        TransferResult.cs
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
/// How a transfer ended (<see cref="ITransferHandler.OnFinishedAsync"/>).
/// </summary>
/// <param name="Request">The request.</param>
/// <param name="State">The final state: <see cref="TransferState.Completed"/>, <see cref="TransferState.Failed"/> or
/// <see cref="TransferState.Cancelled"/>.</param>
/// <param name="StatusCode">The status of the last response, when the server answered.</param>
/// <param name="ResponseFilePath">The file with the body of the last response (also of an error status: for a download
/// a file next to the one asked, deleted when the transfer is forgotten), when there is one.</param>
/// <param name="Error">Why it failed, or <see langword="null"/>.</param>
/// <param name="Attempts">The attempts made.</param>
/// <param name="FinishedAt">When it ended.</param>
public sealed record TransferResult(
	TransferRequest Request,
	TransferState State,
	int? StatusCode,
	string? ResponseFilePath,
	TransferError? Error,
	int Attempts,
	DateTimeOffset FinishedAt)
{
	/// <summary>
	/// Gets the id of the transfer.
	/// </summary>
	public string Id => this.Request.Id;

	/// <summary>
	/// Gets the address the server gave to a resumable upload (<see cref="TransferRequest.Resumable"/>), when it was created:
	/// where the file is, for the app and its server.
	/// </summary>
	public Uri? UploadUri { get; init; }

	/// <summary>
	/// Gets a value indicating whether the server answered with a success status.
	/// </summary>
	public bool Succeeded => this.State == TransferState.Completed;
}
