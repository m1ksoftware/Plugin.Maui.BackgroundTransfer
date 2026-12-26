// --------------------------------------------------------------------------------------------------------------------
// File:        BackgroundTransferOptions.cs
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
/// The options of the library, set with <see cref="AppHostBuilderExtensions.UseBackgroundTransfer"/>.
/// </summary>
public sealed class BackgroundTransferOptions
{
	/// <summary>
	/// Gets or sets the transfers that move bytes at the same time (default 2); the others wait their turn.
	/// </summary>
	public int MaxConcurrentTransfers { get; set; } = 2;

	/// <summary>
	/// Gets or sets the retries of the requests that do not give their own (<see cref="TransferRequest.RetryPolicy"/>).
	/// </summary>
	public TransferRetryPolicy DefaultRetryPolicy { get; set; } = new();

	/// <summary>
	/// Gets or sets how long a connection may take to open (default 30 seconds).
	/// </summary>
	public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(30);

	/// <summary>
	/// Gets or sets how long a transfer may go without moving a byte (default 60 seconds).
	/// </summary>
	public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(60);

	/// <summary>
	/// Gets or sets how long the server may take to answer after the whole request was sent (default 5 minutes: a large
	/// upload may need time to be processed). On iOS and Mac Catalyst the system has one value for both: the larger of this and
	/// <see cref="IdleTimeout"/>.
	/// </summary>
	public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromMinutes(5);

	/// <summary>
	/// Gets or sets the longest time a transfer may take on iOS and Mac Catalyst, waits for the network included (default 1
	/// day): the system stops it after that. Android and the other platforms have no such limit.
	/// </summary>
	public TimeSpan IosResourceTimeout { get; set; } = TimeSpan.FromDays(1);

	/// <summary>
	/// Gets or sets the folder of the records of the library; <see langword="null"/> (default) for a private folder of the
	/// app excluded from the backups of the system on Android, iOS and Mac Catalyst (the records may hold tokens, and a
	/// queue restored on another device would send again).
	/// </summary>
	/// <remarks>
	/// The library does not change what the backups do with a folder set here.
	/// </remarks>
	public string? StoreFolder { get; set; }

	/// <summary>
	/// Gets or sets the notification of the transfers in progress on Android (where the system requires one while the
	/// work runs in the foreground), from the transfers running; <see langword="null"/> (default) for one without words:
	/// the title of the first transfer, the percent and how many are left.
	/// </summary>
	public Func<IReadOnlyList<TransferInfo>, TransferNotification>? ProgressNotification { get; set; }

	/// <summary>
	/// Gets or sets what changes the HTTP client of Android and of the platforms without background transfers (iOS and Mac
	/// Catalyst use their session: <see cref="Ios"/>): it receives the handler of the library, already set, and returns the one to use: the
	/// same (e.g. with a proxy or a check of the certificates), one around it (a <see cref="DelegatingHandler"/>, e.g. for
	/// the log), or another. Called once, when the transfers start; <see langword="null"/> (default) to change nothing.
	/// </summary>
	/// <remarks>
	/// The handler of the library sends no cookies of other transfers, follows the redirects and leaves the responses as they
	/// come (a decompression made by the handler would break the resume of downloads). It is used by more transfers at the
	/// same time, and has no timeout for the whole request: the library checks that the bytes move.
	/// </remarks>
	public Func<SocketsHttpHandler, HttpMessageHandler>? ConfigureHttpHandler { get; set; }

	/// <summary>
	/// Gets the settings of Android.
	/// </summary>
	public AndroidTransferOptions Android { get; } = new();

	/// <summary>
	/// Gets the settings of iOS and Mac Catalyst.
	/// </summary>
	public IosTransferOptions Ios { get; } = new();
}

/// <summary>
/// The settings of the library on iOS and Mac Catalyst (<see cref="BackgroundTransferOptions.Ios"/>): its members exist
/// only in their code (<c>#if IOS || MACCATALYST</c>), their types are of the system.
/// </summary>
public sealed class IosTransferOptions
{
#if IOS || MACCATALYST
	/// <summary>
	/// Gets or sets what changes the configuration of the background session before it is created (e.g. its headers, its
	/// protocols, the shared cookies); <see langword="null"/> (default) to change nothing. Called once, when the transfers
	/// start.
	/// </summary>
	/// <remarks>
	/// The library then sets again <c>SessionSendsLaunchEvents</c>, that it needs to receive the outcomes.
	/// </remarks>
	public Action<Foundation.NSUrlSessionConfiguration>? ConfigureSession { get; set; }

	/// <summary>
	/// Gets or sets what changes each request before it is handed to the system; <see langword="null"/> (default) to change
	/// nothing. Called on any thread, for every request: also those of a resumable upload, and not for a download that goes
	/// on from its data (the system keeps its request).
	/// </summary>
	public Action<Foundation.NSMutableUrlRequest, TransferRequest>? ConfigureRequest { get; set; }
#endif
}

/// <summary>
/// The settings of the library on Android (<see cref="BackgroundTransferOptions.Android"/>).
/// </summary>
public sealed class AndroidTransferOptions
{
	/// <summary>
	/// Gets or sets the id of the channel of the notifications (default <c>background_transfers</c>).
	/// </summary>
	public string ChannelId { get; set; } = "background_transfers";

	/// <summary>
	/// Gets or sets the name of the channel, shown in the settings of the app (e.g. "Transfers", in its language);
	/// <see langword="null"/> (default) for the name of the app.
	/// </summary>
	public string? ChannelName { get; set; }

	/// <summary>
	/// Gets or sets the name of the channel of the outcomes (e.g. "Transfers completed"); <see langword="null"/> (default)
	/// for the name of the app.
	/// </summary>
	public string? ResultsChannelName { get; set; }

	/// <summary>
	/// Gets or sets the name of the drawable of the small icon of the notifications (white on transparent), e.g.
	/// <c>ic_stat_transfer</c>; <see langword="null"/> (default) for the icon of the app.
	/// </summary>
	public string? SmallIcon { get; set; }

	/// <summary>
	/// Gets or sets the id of the notification of the transfers in progress (default 7_401).
	/// </summary>
	public int ProgressNotificationId { get; set; } = 7_401;
}
