// --------------------------------------------------------------------------------------------------------------------
// File:        TransferState.cs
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
/// Where a transfer is.
/// </summary>
public enum TransferState
{
	/// <summary>
	/// Waiting for its turn (<see cref="BackgroundTransferOptions.MaxConcurrentTransfers"/>) or for the system to start it.
	/// </summary>
	Queued,

	/// <summary>
	/// Waiting for a network it may use (none, or only a metered one when <see cref="TransferRequest.AllowMeteredNetwork"/>
	/// is off); it starts by itself when the network comes back.
	/// </summary>
	WaitingForNetwork,

	/// <summary>
	/// Moving bytes.
	/// </summary>
	Running,

	/// <summary>
	/// Failed in a way that may pass (e.g. the connection was lost): it starts again by itself after a pause, within
	/// <see cref="TransferRetryPolicy.MaxRetryDuration"/>.
	/// </summary>
	Retrying,

	/// <summary>
	/// Paused by the app (<see cref="IBackgroundTransferManager.PauseAsync"/>) until it is resumed.
	/// </summary>
	Paused,

	/// <summary>
	/// Done: the server answered with a success status (2xx); the response is on its file.
	/// </summary>
	Completed,

	/// <summary>
	/// Failed for good (<see cref="TransferInfo.Error"/>).
	/// </summary>
	Failed,

	/// <summary>
	/// Canceled by the app.
	/// </summary>
	Cancelled,
}

/// <summary>
/// The states of a transfer.
/// </summary>
public static class TransferStates
{
	/// <summary>
	/// Tells whether a state is final: the transfer will not move anymore.
	/// </summary>
	/// <param name="state">The state.</param>
	/// <returns><see langword="true"/> for <see cref="TransferState.Completed"/>, <see cref="TransferState.Failed"/> and
	/// <see cref="TransferState.Cancelled"/>.</returns>
	public static bool IsFinished(this TransferState state) => state is TransferState.Completed or TransferState.Failed or TransferState.Cancelled;
}
