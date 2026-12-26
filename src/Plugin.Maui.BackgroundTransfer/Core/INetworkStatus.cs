// --------------------------------------------------------------------------------------------------------------------
// File:        INetworkStatus.cs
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
/// The network of the device, as the transfers need it.
/// </summary>
internal interface INetworkStatus
{
	/// <summary>
	/// Occurs when the network changes.
	/// </summary>
	event EventHandler? Changed;

	/// <summary>
	/// Tells whether a transfer may start now.
	/// </summary>
	/// <param name="allowMetered">Whether a metered network (mobile data) may be used.</param>
	/// <returns><see langword="true"/> when there is a network it may use.</returns>
	bool IsAvailable(bool allowMetered);
}

/// <summary>
/// The network from the connectivity of .NET MAUI.
/// </summary>
internal sealed class MauiNetworkStatus : INetworkStatus, IDisposable
{
	/// <summary>
	/// Initializes a new instance of the <see cref="MauiNetworkStatus"/> class.
	/// </summary>
	public MauiNetworkStatus()
	{
		Connectivity.Current.ConnectivityChanged += this.OnConnectivityChanged;
	}

	/// <summary>
	/// Occurs when the network changes.
	/// </summary>
	public event EventHandler? Changed;

	/// <summary>
	/// Tells whether a transfer may start now: a network with internet, not metered when it may not use one. Android tells
	/// it of the network in use (also of a Wi-Fi shared by a phone); elsewhere Wi-Fi and Ethernet count as not metered.
	/// </summary>
	/// <param name="allowMetered">Whether a metered network may be used.</param>
	/// <returns><see langword="true"/> when there is a network it may use.</returns>
	public bool IsAvailable(bool allowMetered)
	{
		IConnectivity connectivity = Connectivity.Current;
		if (connectivity.NetworkAccess is not (NetworkAccess.Internet or NetworkAccess.ConstrainedInternet))
		{
			return false;
		}

		if (allowMetered)
		{
			return true;
		}

#if ANDROID
		if (global::Android.App.Application.Context.GetSystemService(global::Android.Content.Context.ConnectivityService) is global::Android.Net.ConnectivityManager manager)
		{
			return !manager.IsActiveNetworkMetered;
		}
#endif
		IEnumerable<ConnectionProfile> profiles = connectivity.ConnectionProfiles;
		return profiles.Any(p => p is ConnectionProfile.WiFi or ConnectionProfile.Ethernet);
	}

	/// <summary>
	/// Stops following the network.
	/// </summary>
	public void Dispose() => Connectivity.Current.ConnectivityChanged -= this.OnConnectivityChanged;

	/// <summary>
	/// The network changed.
	/// </summary>
	/// <param name="sender">The connectivity.</param>
	/// <param name="e">The new network.</param>
	private void OnConnectivityChanged(object? sender, ConnectivityChangedEventArgs e) => this.Changed?.Invoke(this, EventArgs.Empty);
}
