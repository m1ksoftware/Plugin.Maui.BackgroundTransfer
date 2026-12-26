// --------------------------------------------------------------------------------------------------------------------
// File:        ProgressMeter.cs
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
/// The speed of a transfer over the last seconds (not the average from the start, which hides a slowdown).
/// </summary>
/// <param name="window">The time the speed is measured over.</param>
internal sealed class ProgressMeter(TimeSpan window)
{
	/// <summary>
	/// The samples: time and bytes moved, the oldest first.
	/// </summary>
	private readonly Queue<(DateTimeOffset Time, long Bytes)> samples = new();

	/// <summary>
	/// The bytes of the last sample.
	/// </summary>
	private long lastBytes;

	/// <summary>
	/// Adds a sample and gives the speed.
	/// </summary>
	/// <param name="now">Now.</param>
	/// <param name="bytes">The bytes moved so far.</param>
	/// <returns>The bytes per second over the window; 0 until two samples are at least a quarter of a second apart.</returns>
	public double Add(DateTimeOffset now, long bytes)
	{
		if (this.samples.Count > 0 && bytes < this.lastBytes)
		{
			// A new attempt from the start
			this.samples.Clear();
		}

		this.lastBytes = bytes;
		this.samples.Enqueue((now, bytes));
		while (this.samples.Count > 2 && now - this.samples.Peek().Time > window)
		{
			this.samples.Dequeue();
		}

		(DateTimeOffset firstTime, long firstBytes) = this.samples.Peek();
		double seconds = (now - firstTime).TotalSeconds;
		return seconds >= 0.25 ? Math.Max(0, (bytes - firstBytes) / seconds) : 0;
	}
}
