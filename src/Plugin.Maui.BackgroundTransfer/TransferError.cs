// --------------------------------------------------------------------------------------------------------------------
// File:        TransferError.cs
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
/// Why a transfer failed.
/// </summary>
public enum TransferErrorKind
{
	/// <summary>
	/// There was no network it could use.
	/// </summary>
	NoNetwork,

	/// <summary>
	/// The connection was lost while transferring (network dropped, server closed it).
	/// </summary>
	ConnectionLost,

	/// <summary>
	/// The server could not be reached: name not found, connection refused, host down.
	/// </summary>
	HostUnreachable,

	/// <summary>
	/// The secure connection failed (certificate not trusted, protocol not supported).
	/// </summary>
	SecureConnectionFailed,

	/// <summary>
	/// The connection could not be opened in time.
	/// </summary>
	ConnectTimeout,

	/// <summary>
	/// No byte moved for <see cref="BackgroundTransferOptions.IdleTimeout"/> while transferring.
	/// </summary>
	IdleTimeout,

	/// <summary>
	/// The request was sent but the server did not answer within <see cref="BackgroundTransferOptions.ResponseTimeout"/>
	/// (e.g. still processing a large upload).
	/// </summary>
	ResponseTimeout,

	/// <summary>
	/// The server answered with a status that is not a success (<see cref="TransferError.StatusCode"/>); its response is
	/// on the response file.
	/// </summary>
	HttpStatus,

	/// <summary>
	/// A file of the device could not be read or written (missing, no space, no permission).
	/// </summary>
	LocalFile,

	/// <summary>
	/// The time for the retries passed (<see cref="TransferRetryPolicy.MaxRetryDuration"/>) while waiting for the network.
	/// </summary>
	Expired,

	/// <summary>
	/// The system stopped the transfer (e.g. the time of the background work ran out) and it could not go on.
	/// </summary>
	Interrupted,

	/// <summary>
	/// Another error.
	/// </summary>
	Unknown,
}

/// <summary>
/// Why a transfer failed, with the details for the app and its log.
/// </summary>
/// <param name="Kind">The kind of the error.</param>
/// <param name="Message">A description for the log (in English, from the system), not for the user.</param>
/// <param name="StatusCode">The status of the response, when the server answered.</param>
/// <param name="RequestFullySent">
/// Whether the whole request reached the network before the failure: the server may have done the work (e.g. stored an
/// upload) even if its answer was lost, so a new request could do it twice.
/// </param>
public sealed record TransferError(TransferErrorKind Kind, string Message, int? StatusCode = null, bool RequestFullySent = false)
{
	/// <summary>
	/// Gets a value indicating whether the error is of a kind that may pass by itself (network, timeouts), so a new attempt
	/// makes sense; the statuses are judged by <see cref="TransferRetryPolicy.RetryableStatusCodes"/>.
	/// </summary>
	public bool IsTransient => this.Kind is TransferErrorKind.NoNetwork or TransferErrorKind.ConnectionLost or TransferErrorKind.HostUnreachable
		or TransferErrorKind.ConnectTimeout or TransferErrorKind.IdleTimeout or TransferErrorKind.ResponseTimeout or TransferErrorKind.Interrupted;
}
