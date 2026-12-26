// --------------------------------------------------------------------------------------------------------------------
// File:        BackgroundTransferPlatform.Android.cs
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
using Plugin.Maui.BackgroundTransfer.Platforms.Android;

namespace Plugin.Maui.BackgroundTransfer;

/// <summary>
/// The parts of the library on Android.
/// </summary>
public static partial class BackgroundTransferPlatform
{
	/// <summary>
	/// Gets the platform created, for the worker.
	/// </summary>
	internal static ITransferPlatform? Current { get; private set; }

	/// <summary>
	/// Gets the container of the app, which moves at its updates, or <see langword="null"/> where it does not.
	/// </summary>
	internal static string? HomeFolder => null;

	/// <summary>
	/// Asks the permission of the notifications (Android 13+), once, e.g. before the first transfer: without it the
	/// transfers work, their notifications are not shown.
	/// </summary>
	/// <returns><see langword="true"/> when granted.</returns>
	public static async Task<bool> RequestNotificationPermissionAsync()
	{
		if (!OperatingSystem.IsAndroidVersionAtLeast(33))
		{
			return true;
		}

		PermissionStatus status = await MainThread.InvokeOnMainThreadAsync(() => Permissions.RequestAsync<Permissions.PostNotifications>()).ConfigureAwait(false);
		return status == PermissionStatus.Granted;
	}

	/// <summary>
	/// Creates what moves the bytes: WorkManager.
	/// </summary>
	/// <param name="options">The options.</param>
	/// <param name="logger">The log.</param>
	/// <returns>The platform.</returns>
	internal static ITransferPlatform Create(BackgroundTransferOptions options, ILogger logger)
	{
		var platform = new AndroidTransferPlatform(options, logger);
		Current = platform;
		return platform;
	}

	/// <summary>
	/// Creates what shows the notifications of the outcomes.
	/// </summary>
	/// <param name="options">The options.</param>
	/// <returns>The notifier.</returns>
	internal static ITransferNotifier CreateNotifier(BackgroundTransferOptions options) => new AndroidTransferNotifier(options);

	/// <summary>
	/// Gives the default folder of the records: in the folder the system never backs up, where WorkManager keeps its own
	/// queue too. The records of the versions that kept them in the data of the app are moved there.
	/// </summary>
	/// <param name="appDataFolder">The folder in the data of the app.</param>
	/// <returns>The folder.</returns>
	internal static string PrepareStoreFolder(string appDataFolder)
		=> global::Android.App.Application.Context.NoBackupFilesDir?.AbsolutePath is string folder
			? TransferStore.MoveFolder(appDataFolder, Path.Combine(folder, TransferStore.DefaultFolderName))
			: appDataFolder;

	/// <summary>
	/// Starts following the transfers with the process of the app, when the application is created: also when the system
	/// starts the process without an activity (WorkManager, after a restart of the device).
	/// </summary>
	/// <param name="events">The events of the life of the app.</param>
	internal static void ConfigureLifecycle(ILifecycleBuilder events)
		=> events.AddAndroid(android => android.OnApplicationCreate(_ => AppHostBuilderExtensions.StartFromApp()));
}
