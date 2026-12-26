// --------------------------------------------------------------------------------------------------------------------
// File:        MauiProgram.cs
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
/// Creates the app.
/// </summary>
public static class MauiProgram
{
	/// <summary>
	/// Creates the app, with the transfers of the library: two at a time, retries within 10 minutes, the notifications of
	/// the outcomes written by <see cref="SampleTransferHandler"/>.
	/// </summary>
	/// <returns>The app.</returns>
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.UseBackgroundTransfer<SampleTransferHandler>(options =>
			{
				options.MaxConcurrentTransfers = 2;
				options.DefaultRetryPolicy = new TransferRetryPolicy { MaxRetryDuration = TimeSpan.FromMinutes(10) };
				options.Android.ChannelName = "Transfers";
				options.Android.ResultsChannelName = "Transfers completed";
				options.ProgressNotification = active => new TransferNotification(
					active.Count == 1 ? active[0].Request.Title ?? "Transfer" : $"{active.Count} transfers",
					active.FirstOrDefault(t => t.State == TransferState.Running)?.Progress.Fraction is double f ? $"{f:P0}" : "Waiting");
			});

		return builder.Build();
	}
}
