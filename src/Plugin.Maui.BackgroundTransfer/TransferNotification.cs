// --------------------------------------------------------------------------------------------------------------------
// File:        TransferNotification.cs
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
/// A notification of the system about transfers: the app writes the texts (the library has none of its own).
/// </summary>
/// <param name="Title">The title, e.g. "Photo sent".</param>
/// <param name="Text">The text, e.g. the name of the file and of the document it belongs to.</param>
public sealed record TransferNotification(string Title, string Text)
{
	/// <summary>
	/// Gets a value indicating whether the notification is shown also while the app is on screen (default
	/// <see langword="false"/>: the app shows the outcome in its own interface).
	/// </summary>
	public bool ShowInForeground { get; init; }
}
