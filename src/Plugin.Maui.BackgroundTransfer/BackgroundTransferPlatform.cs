// --------------------------------------------------------------------------------------------------------------------
// File:        BackgroundTransferPlatform.cs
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

using Microsoft.Extensions.Logging;
using Microsoft.Maui.LifecycleEvents;
using Plugin.Maui.BackgroundTransfer.Core;

namespace Plugin.Maui.BackgroundTransfer;

/// <summary>
/// The parts of the library that differ by platform: what moves the bytes, the notifications, the start with the app.
/// </summary>
public static partial class BackgroundTransferPlatform
{
#if !ANDROID && !IOS && !MACCATALYST
	/// <summary>
	/// Gets the container of the app, which moves at its updates, or <see langword="null"/> where it does not.
	/// </summary>
	internal static string? HomeFolder => null;

	/// <summary>
	/// Asks the permission of the notifications: nothing to ask on this platform (it shows none).
	/// </summary>
	/// <returns><see langword="true"/>.</returns>
	public static Task<bool> RequestNotificationPermissionAsync() => Task.FromResult(true);

	/// <summary>
	/// Creates what moves the bytes: the managed engine in the process.
	/// </summary>
	/// <param name="options">The options.</param>
	/// <param name="logger">The log.</param>
	/// <returns>The platform.</returns>
	internal static ITransferPlatform Create(BackgroundTransferOptions options, ILogger logger)
		=> new InProcessTransferPlatform(new ManagedTransferRunner(null, options, TimeProvider.System), new MauiNetworkStatus(), TimeProvider.System);

	/// <summary>
	/// Creates what shows the notifications: none.
	/// </summary>
	/// <param name="options">The options.</param>
	/// <returns>The notifier.</returns>
	internal static ITransferNotifier CreateNotifier(BackgroundTransferOptions options) => new NullTransferNotifier();

	/// <summary>
	/// Gives the default folder of the records: the one in the data of the app.
	/// </summary>
	/// <param name="appDataFolder">The folder in the data of the app.</param>
	/// <returns>The folder.</returns>
	internal static string PrepareStoreFolder(string appDataFolder) => appDataFolder;

	/// <summary>
	/// Hooks the start of the app: nothing (the transfers start with the first use of the manager).
	/// </summary>
	/// <param name="events">The events of the life of the app.</param>
	internal static void ConfigureLifecycle(ILifecycleBuilder events)
	{
	}
#endif
}
