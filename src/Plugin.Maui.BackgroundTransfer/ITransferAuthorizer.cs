// --------------------------------------------------------------------------------------------------------------------
// File:        ITransferAuthorizer.cs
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
/// Renews the authorization of a transfer refused with 401 (e.g. a token expired while the transfer waited): implemented
/// by the same class as <see cref="ITransferHandler"/>, when the app wants it. Without it a 401 is a failure like the
/// others.
/// </summary>
/// <remarks>
/// <para>
/// The renewal does not count as an attempt of <see cref="TransferRetryPolicy.MaxAttempts"/>, and it is made also for a
/// request that cannot be repeated: with a 401 the server did not do the work. A transfer is renewed at most 3 times
/// (until it is paused and resumed by the app): a token refused right after its renewal does not send a large file
/// forever.
/// </para>
/// <para>
/// It is called on a background thread, perhaps with no page on screen, and for one transfer at a time: more transfers
/// refused together do not ask more tokens at once. Compare the token of <see cref="TransferUnauthorized.Request"/> with
/// the one the app has now, and return the latter when it is newer.
/// </para>
/// </remarks>
public interface ITransferAuthorizer
{
	/// <summary>
	/// The server refused a transfer with 401: the app gives the headers for its next attempt.
	/// </summary>
	/// <param name="unauthorized">The transfer refused.</param>
	/// <param name="cancellationToken">Canceled when the time given (about 25 seconds) is over.</param>
	/// <returns>
	/// The headers to set (e.g. <c>Authorization</c>): they replace those with the same name, the others stay;
	/// <see langword="null"/> to give up: the transfer fails with its 401 and goes to
	/// <see cref="ITransferHandler.OnFinishedAsync"/>. Throw when the token cannot be asked now (e.g. no network): it is
	/// asked again after a pause, within the retries of the transfer.
	/// </returns>
	Task<IReadOnlyDictionary<string, string>?> RenewAuthorizationAsync(TransferUnauthorized unauthorized, CancellationToken cancellationToken);
}

/// <summary>
/// A transfer refused with 401 (<see cref="ITransferAuthorizer.RenewAuthorizationAsync"/>).
/// </summary>
/// <param name="Request">The request, with the headers refused.</param>
/// <param name="Renewals">The renewals already made for this transfer: 0 the first time.</param>
/// <param name="ResponseFilePath">The file with the body of the 401, when there is one.</param>
public sealed record TransferUnauthorized(TransferRequest Request, int Renewals, string? ResponseFilePath);
