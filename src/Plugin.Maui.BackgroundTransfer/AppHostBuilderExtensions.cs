// --------------------------------------------------------------------------------------------------------------------
// File:        AppHostBuilderExtensions.cs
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

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.LifecycleEvents;
using Plugin.Maui.BackgroundTransfer.Core;

namespace Plugin.Maui.BackgroundTransfer;

/// <summary>
/// Registers the library in a .NET MAUI app.
/// </summary>
public static class AppHostBuilderExtensions
{
	/// <summary>
	/// Registers the transfers (<see cref="IBackgroundTransferManager"/>) and starts following them with the app, also when
	/// the system starts it in the background to deliver an outcome: call it in <c>MauiProgram.CreateMauiApp</c>.
	/// </summary>
	/// <typeparam name="THandler">The code of the app that learns how each transfer ended, registered as a singleton.</typeparam>
	/// <param name="builder">The builder of the app.</param>
	/// <param name="configure">Sets the options, or <see langword="null"/> for the defaults.</param>
	/// <returns>The same builder.</returns>
	/// <remarks>
	/// On iOS and Mac Catalyst the app delegate must hand the events of the background session to the library
	/// (<c>BackgroundTransferPlatform.HandleEventsForBackgroundUrl</c>), see the README.
	/// </remarks>
	public static MauiAppBuilder UseBackgroundTransfer<THandler>(this MauiAppBuilder builder, Action<BackgroundTransferOptions>? configure = null)
		where THandler : class, ITransferHandler
	{
		builder.Services.AddSingleton<ITransferHandler, THandler>();
		return builder.UseBackgroundTransfer(configure);
	}

	/// <summary>
	/// Registers the transfers (<see cref="IBackgroundTransferManager"/>) without a handler of the app (the outcomes are
	/// followed with the events or <see cref="IBackgroundTransferManager.WatchAsync"/>).
	/// </summary>
	/// <param name="builder">The builder of the app.</param>
	/// <param name="configure">Sets the options, or <see langword="null"/> for the defaults.</param>
	/// <returns>The same builder.</returns>
	public static MauiAppBuilder UseBackgroundTransfer(this MauiAppBuilder builder, Action<BackgroundTransferOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(builder);
		var options = new BackgroundTransferOptions();
		configure?.Invoke(options);
		builder.Services.AddSingleton(options);
		builder.Services.AddSingleton(provider =>
		{
			var store = new TransferStore(options.StoreFolder
				?? BackgroundTransferPlatform.PrepareStoreFolder(Path.Combine(FileSystem.AppDataDirectory, TransferStore.DefaultFolderName)));
			var roots = new PathRoots(FileSystem.AppDataDirectory, FileSystem.CacheDirectory, store.ResponsesFolder, BackgroundTransferPlatform.HomeFolder);
			ILogger logger = provider.GetService<ILoggerFactory>()?.CreateLogger("Plugin.Maui.BackgroundTransfer") ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
			ITransferPlatform platform = BackgroundTransferPlatform.Create(options, logger);
			return new TransferCoordinator(
				options,
				store,
				roots,
				platform,
				() => provider.GetService<ITransferHandler>(),
				BackgroundTransferPlatform.CreateNotifier(options),
				TimeProvider.System,
				logger);
		});
		builder.Services.AddSingleton<IBackgroundTransferManager>(provider => provider.GetRequiredService<TransferCoordinator>());
		builder.ConfigureLifecycleEvents(events => BackgroundTransferPlatform.ConfigureLifecycle(events));
		return builder;
	}

	/// <summary>
	/// Starts following the transfers (records read, background session reconnected, outcomes not delivered delivered):
	/// called at the start of the app.
	/// </summary>
	internal static void StartFromApp()
	{
		if (IPlatformApplication.Current?.Services.GetService<TransferCoordinator>() is TransferCoordinator coordinator)
		{
			coordinator.EnsureStarted();
		}
	}
}
