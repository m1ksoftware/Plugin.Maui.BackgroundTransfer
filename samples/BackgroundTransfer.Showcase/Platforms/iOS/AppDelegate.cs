// --------------------------------------------------------------------------------------------------------------------
// File:        AppDelegate.cs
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

using Foundation;
using Plugin.Maui.BackgroundTransfer;
using UIKit;

namespace BackgroundTransfer.Showcase;

/// <summary>
/// The iOS application delegate: it hands the events of the background session to the library.
/// </summary>
[Register("AppDelegate")]
public class AppDelegate : MauiUIApplicationDelegate
{
	/// <summary>
	/// Creates the MAUI app.
	/// </summary>
	/// <returns>The app.</returns>
	protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

	/// <summary>
	/// The system started the app in the background to deliver the outcomes of the transfers.
	/// </summary>
	/// <param name="application">The app.</param>
	/// <param name="sessionIdentifier">The identifier of the session.</param>
	/// <param name="completionHandler">Called when the events were handled.</param>
	[Export("application:handleEventsForBackgroundURLSession:completionHandler:")]
	public void HandleEventsForBackgroundUrl(UIApplication application, string sessionIdentifier, Action completionHandler)
	{
		if (!BackgroundTransferPlatform.HandleEventsForBackgroundUrl(sessionIdentifier, completionHandler))
		{
			completionHandler();
		}
	}
}
