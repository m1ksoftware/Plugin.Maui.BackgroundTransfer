// --------------------------------------------------------------------------------------------------------------------
// File:        ITransferPlatform.cs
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

namespace Plugin.Maui.BackgroundTransfer.Core;

/// <summary>
/// What moves the bytes: the managed loop (Android in WorkManager, the other platforms in the process) or the background
/// session of iOS.
/// </summary>
internal interface ITransferPlatform
{
	/// <summary>
	/// Gets a value indicating whether the attempts found running at start were stopped with the process (managed loop):
	/// they start again. On iOS the system may still be moving them.
	/// </summary>
	bool AttemptsDieWithProcess { get; }

	/// <summary>
	/// Starts following the transfers of the coordinator (once, after the records were read).
	/// </summary>
	/// <param name="coordinator">The coordinator.</param>
	void Start(TransferCoordinator coordinator);

	/// <summary>
	/// Something may start: a transfer enqueued or resumed.
	/// </summary>
	/// <param name="atStart">Whether it is the signal given at the start of the process for the transfers left: a run
	/// already planned by the system is then kept.</param>
	void Kick(bool atStart = false);

	/// <summary>
	/// Stops the attempt in progress of a transfer paused or canceled (its state is already set): its outcome is then
	/// ignored by the coordinator.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="keepPartial">Whether a download keeps what it received (pause).</param>
	/// <returns>A task that completes when asked to stop.</returns>
	Task StopAttemptAsync(string id, bool keepPartial);
}

/// <summary>
/// Shows the notifications of the outcomes.
/// </summary>
internal interface ITransferNotifier
{
	/// <summary>
	/// Shows a notification of an outcome.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="notification">The notification.</param>
	void Show(string id, TransferNotification notification);
}

/// <summary>
/// No notifications (tests, platforms without them).
/// </summary>
internal sealed class NullTransferNotifier : ITransferNotifier
{
	/// <summary>
	/// Does nothing.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="notification">The notification.</param>
	public void Show(string id, TransferNotification notification)
	{
	}
}

/// <summary>
/// A transfer that may start, as a platform sees it.
/// </summary>
/// <param name="Request">The request, with the paths of the device.</param>
/// <param name="State">Its state.</param>
/// <param name="NextAttemptAt">When it may start, or <see langword="null"/> for now.</param>
/// <param name="Files">Its files.</param>
internal sealed record PendingTransfer(TransferRequest Request, TransferState State, DateTimeOffset? NextAttemptAt, TransferFiles Files)
{
	/// <summary>
	/// Gets the id of the transfer.
	/// </summary>
	public string Id => this.Request.Id;

	/// <summary>
	/// Gets a value indicating whether its authorization has to be renewed instead of starting an attempt
	/// (<see cref="TransferCoordinator.StartRenewal"/>).
	/// </summary>
	public bool NeedsAuthorization { get; init; }

	/// <summary>
	/// Gets a value indicating whether the app is renewing its authorization now.
	/// </summary>
	public bool Renewing { get; init; }

	/// <summary>
	/// Gets the resumable upload, as kept by the attempts before.
	/// </summary>
	public UploadPoint Upload { get; init; } = UploadPoint.None;
}
