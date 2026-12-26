// --------------------------------------------------------------------------------------------------------------------
// File:        ITransferHandler.cs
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
/// The code of the app that learns how each transfer ended: registered at start
/// (<see cref="AppHostBuilderExtensions.UseBackgroundTransfer"/>), and called also when the system starts the app in the
/// background only to deliver the outcome (iOS), or from the background work (Android).
/// </summary>
/// <remarks>
/// <para>
/// Each transfer is delivered once: the library marks it delivered when the method returns. If the app is closed while
/// the method runs, it is delivered again at the next start, so the method should tolerate a repetition (e.g. check the
/// state saved by the app first). It runs on a background thread, perhaps with no page on screen.
/// </para>
/// <para>
/// A method that throws (or does not end within the time given, about 25 seconds) defers the delivery: it is not marked
/// delivered, no notification is shown, and it is tried again at the next start of the process or of the background work
/// (or a minute later in the same process). Throw when the outcome cannot be saved now (e.g. the storage of the app is
/// not ready yet). After 3 tries it is delivered anyway, so a handler that always fails does not hold it forever.
/// </para>
/// </remarks>
public interface ITransferHandler
{
	/// <summary>
	/// A transfer ended: the app reads the response (<see cref="TransferResult.ResponseFilePath"/>), saves the outcome and
	/// may enqueue a new transfer (e.g. with a new token).
	/// </summary>
	/// <param name="result">How it ended.</param>
	/// <param name="cancellationToken">Canceled when the system ends the background time.</param>
	/// <returns>A notification of the outcome to show, or <see langword="null"/> for none.</returns>
	Task<TransferNotification?> OnFinishedAsync(TransferResult result, CancellationToken cancellationToken);
}
