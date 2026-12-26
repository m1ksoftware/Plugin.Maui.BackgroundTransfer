// --------------------------------------------------------------------------------------------------------------------
// File:        SampleTransferHandler.cs
// Project:     BackgroundTransfer.Showcase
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

using Plugin.Maui.BackgroundTransfer;

namespace BackgroundTransfer.Showcase;

/// <summary>
/// Learns how each transfer ended (also with the app in the background or started by the system only for this) and
/// writes the notification of the outcome; it also renews the token of the uploads refused with 401.
/// </summary>
public sealed class SampleTransferHandler : ITransferHandler, ITransferAuthorizer
{
	/// <summary>
	/// Asks the tokens.
	/// </summary>
	private readonly HttpClient client = new();

	/// <summary>
	/// The server refused a token expired: a new one is asked, and the transfer goes on with it.
	/// </summary>
	/// <param name="unauthorized">The transfer refused.</param>
	/// <param name="cancellationToken">Canceled when the time given is over.</param>
	/// <returns>The header with the new token.</returns>
	public async Task<IReadOnlyDictionary<string, string>?> RenewAuthorizationAsync(TransferUnauthorized unauthorized, CancellationToken cancellationToken)
	{
		string token = await this.client.GetStringAsync(new Uri(unauthorized.Request.Uri, "/token"), cancellationToken);
		return new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" };
	}

	/// <summary>
	/// A transfer ended: a short notification with the file and what happened.
	/// </summary>
	/// <param name="result">How it ended.</param>
	/// <param name="cancellationToken">Canceled when the background time ends.</param>
	/// <returns>The notification.</returns>
	public Task<TransferNotification?> OnFinishedAsync(TransferResult result, CancellationToken cancellationToken)
	{
		string file = result.Request.Title ?? result.Id;
		string kind = result.Request.Kind == TransferKind.Upload ? "Upload" : "Download";
		TransferNotification? notification = result.State switch
		{
			TransferState.Completed => new($"{kind} completed", file),
			TransferState.Failed => new($"{kind} failed", $"{file} · {result.Error?.Kind}"),
			_ => null,
		};
		return Task.FromResult(notification);
	}
}
