// --------------------------------------------------------------------------------------------------------------------
// File:        BackgroundTransferPlatform.iOS.cs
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

using Foundation;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.LifecycleEvents;
using Plugin.Maui.BackgroundTransfer.Core;
using Plugin.Maui.BackgroundTransfer.Platforms.iOS;
using UIKit;
using UserNotifications;

namespace Plugin.Maui.BackgroundTransfer;

/// <summary>
/// The parts of the library on iOS and Mac Catalyst.
/// </summary>
public static partial class BackgroundTransferPlatform
{
	/// <summary>
	/// Gets the platform created.
	/// </summary>
	internal static IosTransferPlatform? Current { get; private set; }

	/// <summary>
	/// Gets the container of the app, which moves at its updates, or <see langword="null"/> where it does not.
	/// </summary>
	internal static string? HomeFolder => NSFileManager.HomeDirectory;

	/// <summary>
	/// Asks the permission of the notifications, once, e.g. before the first transfer: without it the transfers work,
	/// their notifications are not shown.
	/// </summary>
	/// <returns><see langword="true"/> when granted.</returns>
	public static async Task<bool> RequestNotificationPermissionAsync()
	{
		(bool granted, _) = await UNUserNotificationCenter.Current.RequestAuthorizationAsync(UNAuthorizationOptions.Alert | UNAuthorizationOptions.Sound).ConfigureAwait(false);
		return granted;
	}

	/// <summary>
	/// Hands the events of the background session to the library: call it from the app delegate, in
	/// <c>[Export("application:handleEventsForBackgroundURLSession:completionHandler:")]</c>. The system starts the app in
	/// the background to deliver the outcomes; the handler is called when they were handled.
	/// </summary>
	/// <param name="sessionIdentifier">The identifier of the session.</param>
	/// <param name="completionHandler">The handler of the system.</param>
	/// <returns><see langword="true"/> when the session is the one of the library (otherwise the app handles it).</returns>
	public static bool HandleEventsForBackgroundUrl(string sessionIdentifier, Action completionHandler)
	{
		if (sessionIdentifier != IosTransferPlatform.SessionIdentifier)
		{
			return false;
		}

		AppHostBuilderExtensions.StartFromApp();
		if (Current != null)
		{
			Current.BackgroundEventsCompletion = completionHandler;
		}
		else
		{
			completionHandler();
		}

		return true;
	}

	/// <summary>
	/// Creates what moves the bytes: the background session.
	/// </summary>
	/// <param name="options">The options.</param>
	/// <param name="logger">The log.</param>
	/// <returns>The platform.</returns>
	internal static ITransferPlatform Create(BackgroundTransferOptions options, ILogger logger)
	{
		var platform = new IosTransferPlatform(options, logger);
		Current = platform;
		return platform;
	}

	/// <summary>
	/// Creates what shows the notifications of the outcomes.
	/// </summary>
	/// <param name="options">The options.</param>
	/// <returns>The notifier.</returns>
	internal static ITransferNotifier CreateNotifier(BackgroundTransferOptions options) => new IosTransferNotifier();

	/// <summary>
	/// Gives the default folder of the records: the one in the data of the app, marked as excluded from the backups
	/// (iCloud and computer). An app for the Mac without the sandbox has the same data folder as the others
	/// (<c>~/Library</c>): it gets a folder of its own in <c>Application Support</c>.
	/// </summary>
	/// <param name="appDataFolder">The folder in the data of the app.</param>
	/// <returns>The folder.</returns>
	internal static string PrepareStoreFolder(string appDataFolder)
	{
#if MACCATALYST
		if (NSBundle.MainBundle.BundleIdentifier is string app && !appDataFolder.Contains(app, StringComparison.OrdinalIgnoreCase)
			&& NSSearchPath.GetDirectories(NSSearchPathDirectory.ApplicationSupportDirectory, NSSearchPathDomain.User) is [string support, ..])
		{
			appDataFolder = Path.Combine(support, app, Path.GetFileName(appDataFolder));
		}
#endif

		try
		{
			// The mark needs the folder; it holds for all its content
			Directory.CreateDirectory(appDataFolder);
			_ = NSFileManager.SetSkipBackupAttribute(appDataFolder, true);

			// Read also with the device locked, whatever the app chose for its files: the system starts it in the background
			_ = NSFileManager.DefaultManager.SetAttributes(new NSFileAttributes { ProtectionKey = NSFileProtection.CompleteUntilFirstUserAuthentication }, appDataFolder, out _);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			// Tried again at the next start
		}

		return appDataFolder;
	}

	/// <summary>
	/// The observer of the return of the app on screen, kept as long as the app.
	/// </summary>
	private static NSObject? foregroundObserver;

	/// <summary>
	/// Starts following the transfers at the start of the app (the session is reconnected), and checks them again when
	/// the app comes back.
	/// </summary>
	/// <param name="events">The events of the life of the app.</param>
	internal static void ConfigureLifecycle(ILifecycleBuilder events)
	{
		events.AddiOS(ios => ios
			.FinishedLaunching((_, _) =>
			{
				AppHostBuilderExtensions.StartFromApp();
				return true;
			}));

		// The notification, not the method of the delegate: the system does not call that one in an app with scenes
		foregroundObserver ??= UIApplication.Notifications.ObserveWillEnterForeground((_, _) => Task.Run(() => Current?.Kick()));
	}
}
