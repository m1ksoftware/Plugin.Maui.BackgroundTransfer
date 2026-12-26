// --------------------------------------------------------------------------------------------------------------------
// File:        IosTransferNotifier.cs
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
using Plugin.Maui.BackgroundTransfer.Core;
using UIKit;
using UserNotifications;

namespace Plugin.Maui.BackgroundTransfer.Platforms.iOS;

/// <summary>
/// The notifications of the outcomes on iOS: local notifications, shown while the app is not on screen (unless asked).
/// </summary>
internal sealed class IosTransferNotifier : ITransferNotifier
{
	/// <summary>
	/// Shows a notification of an outcome.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="notification">The notification.</param>
	public void Show(string id, TransferNotification notification)
	{
		MainThread.BeginInvokeOnMainThread(() =>
		{
			if (UIApplication.SharedApplication.ApplicationState == UIApplicationState.Active && !notification.ShowInForeground)
			{
				return;
			}

			var content = new UNMutableNotificationContent
			{
				Title = notification.Title,
				Body = notification.Text,
				Sound = UNNotificationSound.Default,
			};
			var request = UNNotificationRequest.FromIdentifier("transfer." + id, content, null);
			UNUserNotificationCenter.Current.AddNotificationRequest(request, _ => { });
		});
	}
}
