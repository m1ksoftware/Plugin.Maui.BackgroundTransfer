// --------------------------------------------------------------------------------------------------------------------
// File:        TransferInfo.cs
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
/// The state of a transfer at a moment (a copy: it does not change).
/// </summary>
/// <param name="Request">The request.</param>
/// <param name="State">Where the transfer is.</param>
/// <param name="Progress">The bytes moved, the speed and the time left.</param>
/// <param name="Attempt">The attempt in progress or last made, from 1; 0 before the first.</param>
/// <param name="CreatedAt">When the app enqueued it.</param>
/// <param name="NextAttemptAt">When it starts again after a failure (<see cref="TransferState.Retrying"/>), or <see langword="null"/>.</param>
/// <param name="Error">The last error, or <see langword="null"/>.</param>
public sealed record TransferInfo(
	TransferRequest Request,
	TransferState State,
	TransferProgress Progress,
	int Attempt,
	DateTimeOffset CreatedAt,
	DateTimeOffset? NextAttemptAt,
	TransferError? Error)
{
	/// <summary>
	/// Gets a value indicating whether the outcome of a transfer ended was handed to the app
	/// (<see cref="ITransferHandler"/>, <see cref="IBackgroundTransferManager.TransferFinished"/>); <see langword="false"/>
	/// while it runs and while a delivery that failed waits to be tried again.
	/// </summary>
	public bool Delivered { get; init; }

	/// <summary>
	/// Gets the id of the transfer.
	/// </summary>
	public string Id => this.Request.Id;
}
