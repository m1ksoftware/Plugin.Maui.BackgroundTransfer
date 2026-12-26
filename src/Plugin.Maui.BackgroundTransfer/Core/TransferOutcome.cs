// --------------------------------------------------------------------------------------------------------------------
// File:        TransferOutcome.cs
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
/// How an attempt ended, as an engine reports it.
/// </summary>
/// <param name="StatusCode">The status of the response, when the server answered.</param>
/// <param name="ResponseFile">The file with the body of the response (path of the device), when there is one.</param>
/// <param name="Error">The error, or <see langword="null"/> for a response received.</param>
internal sealed record TransferOutcome(int? StatusCode, string? ResponseFile, TransferError? Error)
{
	/// <summary>
	/// Gets a value indicating whether the system stopped the attempt (background time over, worker stopped): it starts
	/// again without counting as an attempt.
	/// </summary>
	public bool Interrupted { get; init; }

	/// <summary>
	/// Creates the outcome of an attempt stopped by the system.
	/// </summary>
	/// <param name="message">What stopped it.</param>
	/// <param name="requestSent">Whether the whole request had reached the network (the coordinator then does not send a
	/// request that cannot be repeated again).</param>
	/// <returns>The outcome.</returns>
	public static TransferOutcome InterruptedBySystem(string message, bool requestSent = false)
		=> new(null, null, new TransferError(TransferErrorKind.Interrupted, message, null, requestSent)) { Interrupted = true };
}

/// <summary>
/// What follows an attempt.
/// </summary>
/// <param name="State">The new state: <see cref="TransferState.Retrying"/>, <see cref="TransferState.Completed"/> or
/// <see cref="TransferState.Failed"/>.</param>
/// <param name="NextAttemptAt">When the next attempt may start (for <see cref="TransferState.Retrying"/>).</param>
/// <param name="Error">The error to keep (for <see cref="TransferState.Failed"/> the final one).</param>
internal sealed record RetryDecision(TransferState State, DateTimeOffset? NextAttemptAt, TransferError? Error)
{
	/// <summary>
	/// Decides what follows an attempt.
	/// </summary>
	/// <param name="request">The request.</param>
	/// <param name="policy">The retries.</param>
	/// <param name="attempt">The attempt that ended, from 1.</param>
	/// <param name="firstStartedAt">When the first attempt started.</param>
	/// <param name="outcome">How it ended.</param>
	/// <param name="now">Now.</param>
	/// <returns>What follows.</returns>
	public static RetryDecision Decide(TransferRequest request, TransferRetryPolicy policy, int attempt, DateTimeOffset firstStartedAt, TransferOutcome outcome, DateTimeOffset now)
	{
		TransferError? error = outcome.Error;
		if (error == null && outcome.StatusCode is >= 200 and < 300)
		{
			return new(TransferState.Completed, null, null);
		}

		error ??= new TransferError(TransferErrorKind.HttpStatus, $"The server answered {outcome.StatusCode}.", outcome.StatusCode);

		// A resumable upload: another request still holds it (423, often the one cut), or the bytes did not match
		bool retryable = error.Kind == TransferErrorKind.HttpStatus
			? error.StatusCode is int status && (policy.RetryableStatusCodes.Contains(status) || (request.Resumable != null && status is 409 or 423 or 460))
			: error.IsTransient;
		// 503 and 429 tell that the server did not do the work: they are retried even after the whole request was sent
		bool notProcessed = error.Kind == TransferErrorKind.HttpStatus && (error.StatusCode is 503 or 429);
		if (retryable && error.RequestFullySent && !notProcessed && !policy.RetryWhenRequestSent && !request.EffectiveIdempotent)
		{
			retryable = false;
		}

		// A stop of the system is not a failure: it does not count as an attempt, nor ends a transfer that takes longer
		// than the time of the retries; the others within their number and time
		int counted = outcome.Interrupted ? attempt - 1 : attempt;
		DateTimeOffset next = now + (outcome.Interrupted ? TimeSpan.Zero : policy.DelayBefore(counted + 1));
		if (!retryable || counted >= Math.Max(1, policy.MaxAttempts) || (!outcome.Interrupted && next - firstStartedAt > policy.MaxRetryDuration))
		{
			return new(TransferState.Failed, null, error);
		}

		return new(TransferState.Retrying, next, error);
	}
}
