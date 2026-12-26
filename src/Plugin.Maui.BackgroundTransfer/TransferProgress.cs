// --------------------------------------------------------------------------------------------------------------------
// File:        TransferProgress.cs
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
/// The progress of a transfer: the bytes moved (sent for an upload, received for a download), the speed over the last
/// seconds and the time left.
/// </summary>
/// <param name="BytesTransferred">The bytes moved.</param>
/// <param name="TotalBytes">The bytes to move, or <see langword="null"/> when not known (a response without length).</param>
/// <param name="BytesPerSecond">The speed over the last seconds, 0 when not known.</param>
public readonly record struct TransferProgress(long BytesTransferred, long? TotalBytes, double BytesPerSecond)
{
	/// <summary>
	/// Gets the part moved, from 0 to 1, or <see langword="null"/> when the total is not known.
	/// </summary>
	public double? Fraction => this.TotalBytes is > 0 ? Math.Clamp((double)this.BytesTransferred / this.TotalBytes.Value, 0, 1) : null;

	/// <summary>
	/// Gets the time left at the current speed, or <see langword="null"/> when it cannot be told honestly.
	/// </summary>
	public TimeSpan? EstimatedTimeLeft
		=> this.TotalBytes is > 0 && this.BytesPerSecond > 0 && this.BytesTransferred <= this.TotalBytes
			? TimeSpan.FromSeconds((this.TotalBytes.Value - this.BytesTransferred) / this.BytesPerSecond)
			: null;
}
