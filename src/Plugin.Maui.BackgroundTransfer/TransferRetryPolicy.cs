// --------------------------------------------------------------------------------------------------------------------
// File:        TransferRetryPolicy.cs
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
/// When a failed transfer starts again by itself: errors that may pass (<see cref="TransferError.IsTransient"/>) and the
/// statuses listed, within a time and a number of attempts, with a pause that grows.
/// </summary>
public sealed record TransferRetryPolicy
{
	/// <summary>
	/// Gets a policy without retries: every failure is final.
	/// </summary>
	public static TransferRetryPolicy None { get; } = new() { MaxAttempts = 1 };

	/// <summary>
	/// Gets the time from the first attempt after which no new attempt starts (default 1 hour): a transfer waiting for the
	/// network fails with <see cref="TransferErrorKind.Expired"/>. A transfer running at that time is not stopped, and
	/// starts again after a stop of the system (e.g. the background time over).
	/// </summary>
	public TimeSpan MaxRetryDuration { get; init; } = TimeSpan.FromHours(1);

	/// <summary>
	/// Gets the attempts at most, the first included (default 10). The waits for the network do not count.
	/// </summary>
	public int MaxAttempts { get; init; } = 10;

	/// <summary>
	/// Gets the pause before the second attempt (default 5 seconds); each next pause is <see cref="BackoffFactor"/> times
	/// longer, up to <see cref="MaxDelay"/>.
	/// </summary>
	public TimeSpan InitialDelay { get; init; } = TimeSpan.FromSeconds(5);

	/// <summary>
	/// Gets the longest pause between two attempts (default 5 minutes).
	/// </summary>
	public TimeSpan MaxDelay { get; init; } = TimeSpan.FromMinutes(5);

	/// <summary>
	/// Gets how much each pause grows (default 2).
	/// </summary>
	public double BackoffFactor { get; init; } = 2;

	/// <summary>
	/// Gets the statuses of the server that are retried (default 408, 429, 502, 503, 504: busy or gateways); the others
	/// are final, their response on the file for the app.
	/// </summary>
	public IReadOnlySet<int> RetryableStatusCodes { get; init; } = new HashSet<int> { 408, 429, 502, 503, 504 };

	/// <summary>
	/// Gets a value indicating whether a request that reached the network entirely is sent again after a failure (default
	/// <see langword="false"/>): the server may have done the work already (<see cref="TransferError.RequestFullySent"/>),
	/// so the app decides (e.g. it checks whether the upload is on the server). The requests that can be repeated
	/// (<see cref="TransferRequest.EffectiveIdempotent"/>: <c>GET</c>, <c>HEAD</c>, <c>PUT</c>, <c>DELETE</c>,
	/// <c>OPTIONS</c>, or <see cref="TransferRequest.Idempotent"/> set) are always retried, and so are the statuses 503 and
	/// 429 (the server did not do the work). It holds also when the system stops an attempt (background time over, process
	/// closed) after the whole request was sent: the transfer then fails with <see cref="TransferErrorKind.Interrupted"/>
	/// and <see cref="TransferError.RequestFullySent"/>, instead of starting again.
	/// </summary>
	public bool RetryWhenRequestSent { get; init; }

	/// <summary>
	/// Gives the pause before an attempt.
	/// </summary>
	/// <param name="attempt">The attempt, from 1 (the first has no pause).</param>
	/// <returns>The pause.</returns>
	public TimeSpan DelayBefore(int attempt)
	{
		if (attempt <= 1)
		{
			return TimeSpan.Zero;
		}

		double seconds = this.InitialDelay.TotalSeconds * Math.Pow(Math.Max(1, this.BackoffFactor), attempt - 2);
		return TimeSpan.FromSeconds(Math.Min(seconds, this.MaxDelay.TotalSeconds));
	}
}
