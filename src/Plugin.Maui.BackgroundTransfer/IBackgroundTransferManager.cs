// --------------------------------------------------------------------------------------------------------------------
// File:        IBackgroundTransferManager.cs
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
/// The transfers of the app: enqueued, followed, paused, resumed, canceled. Registered by
/// <see cref="AppHostBuilderExtensions.UseBackgroundTransfer"/> (a singleton).
/// </summary>
public interface IBackgroundTransferManager
{
	/// <summary>
	/// Occurs when a transfer changes: state, progress (at most a few times per second), error. Raised on a background
	/// thread.
	/// </summary>
	event EventHandler<TransferInfo>? TransferUpdated;

	/// <summary>
	/// Occurs when a transfer ends, after the app was told (<see cref="ITransferHandler"/>). Raised on a background thread.
	/// </summary>
	event EventHandler<TransferResult>? TransferFinished;

	/// <summary>
	/// Enqueues a transfer: it starts as soon as its turn and the network allow, also with the app in the background.
	/// </summary>
	/// <param name="request">The transfer.</param>
	/// <returns>Its state.</returns>
	/// <exception cref="ArgumentException">The request is not valid.</exception>
	/// <exception cref="InvalidOperationException">A transfer with the same id is not forgotten yet
	/// (<see cref="ForgetAsync"/>).</exception>
	Task<TransferInfo> EnqueueAsync(TransferRequest request);

	/// <summary>
	/// Cancels a transfer not ended: it stops, its partial files are deleted, and it ends as
	/// <see cref="TransferState.Cancelled"/>.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <returns><see langword="true"/> when it was canceled; <see langword="false"/> when missing or already ended.</returns>
	Task<bool> CancelAsync(string id);

	/// <summary>
	/// Pauses a transfer not ended until <see cref="ResumeAsync"/>: a download keeps what it received (when it can go on
	/// from there), an upload starts again from the beginning.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <returns><see langword="true"/> when it was paused.</returns>
	Task<bool> PauseAsync(string id);

	/// <summary>
	/// Resumes a paused transfer.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <returns><see langword="true"/> when it was resumed; <see langword="false"/> when it was not paused, or when it was
	/// paused after its whole request was sent and cannot be repeated: it then fails with
	/// <see cref="TransferError.RequestFullySent"/>.</returns>
	Task<bool> ResumeAsync(string id);

	/// <summary>
	/// Gives the state of a transfer.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <returns>The state, or <see langword="null"/> when missing (never enqueued, or forgotten).</returns>
	Task<TransferInfo?> GetAsync(string id);

	/// <summary>
	/// Gives the state of every transfer not forgotten, in the order they were enqueued.
	/// </summary>
	/// <returns>The transfers.</returns>
	Task<IReadOnlyList<TransferInfo>> GetAllAsync();

	/// <summary>
	/// Waits for a transfer to end.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="cancellationToken">Stops waiting (the transfer goes on).</param>
	/// <returns>How it ended.</returns>
	/// <exception cref="KeyNotFoundException">There is no such transfer.</exception>
	Task<TransferResult> WatchAsync(string id, CancellationToken cancellationToken = default);

	/// <summary>
	/// Forgets an ended transfer: its record and the response file of the library are deleted, and its id may be used
	/// again. A transfer not ended is canceled first.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <returns>A task that completes when forgotten.</returns>
	Task ForgetAsync(string id);
}
