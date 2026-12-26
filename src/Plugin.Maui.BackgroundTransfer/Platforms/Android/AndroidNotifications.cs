// --------------------------------------------------------------------------------------------------------------------
// File:        AndroidNotifications.cs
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

using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.App;
using AndroidX.Work;
using Microsoft.Extensions.Logging;
using Plugin.Maui.BackgroundTransfer.Core;

namespace Plugin.Maui.BackgroundTransfer.Platforms.Android;

/// <summary>
/// The notifications of the transfers on Android: the channels, the icon, the tap that opens the app.
/// </summary>
internal static class AndroidNotifications
{
	/// <summary>
	/// The suffix of the channel of the outcomes (the progress has a quiet channel of its own).
	/// </summary>
	private const string ResultsSuffix = ".results";

	/// <summary>
	/// Builds a notification.
	/// </summary>
	/// <param name="context">The context of the app.</param>
	/// <param name="options">The options.</param>
	/// <param name="results">Whether it tells an outcome (or the progress).</param>
	/// <param name="title">The title.</param>
	/// <param name="text">The text.</param>
	/// <returns>The builder, to add the progress.</returns>
	public static NotificationCompat.Builder Create(Context context, BackgroundTransferOptions options, bool results, string title, string text)
	{
		string channel = EnsureChannel(context, options, results);
		var builder = new NotificationCompat.Builder(context, channel);
		builder.SetContentTitle(title);
		builder.SetContentText(text);
		builder.SetSmallIcon(SmallIcon(context, options));
		builder.SetOnlyAlertOnce(true);
		builder.SetAutoCancel(results);
		builder.SetOngoing(!results);
		builder.SetSilent(!results);
		builder.SetCategory(results ? NotificationCompat.CategoryStatus : NotificationCompat.CategoryProgress);
		Intent? launch = context.PackageManager?.GetLaunchIntentForPackage(context.PackageName!);
		if (launch != null)
		{
			launch.SetFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
			builder.SetContentIntent(PendingIntent.GetActivity(context, 0, launch, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent));
		}

		return builder;
	}

	/// <summary>
	/// Gives the name of the app, for the channels without a name.
	/// </summary>
	/// <param name="context">The context of the app.</param>
	/// <returns>The name.</returns>
	public static string AppName(Context context)
		=> context.ApplicationInfo?.LoadLabel(context.PackageManager!) ?? context.PackageName ?? "App";

	/// <summary>
	/// Creates the channel, once (Android 8+).
	/// </summary>
	/// <param name="context">The context of the app.</param>
	/// <param name="options">The options.</param>
	/// <param name="results">Whether the channel of the outcomes.</param>
	/// <returns>The id of the channel.</returns>
	private static string EnsureChannel(Context context, BackgroundTransferOptions options, bool results)
	{
		string id = options.Android.ChannelId + (results ? ResultsSuffix : string.Empty);
		if (OperatingSystem.IsAndroidVersionAtLeast(26) && context.GetSystemService(Context.NotificationService) is NotificationManager manager && manager.GetNotificationChannel(id) == null)
		{
			string name = (results ? options.Android.ResultsChannelName : options.Android.ChannelName) ?? AppName(context);
			var channel = new NotificationChannel(id, name, results ? NotificationImportance.Default : NotificationImportance.Low);
			manager.CreateNotificationChannel(channel);
		}

		return id;
	}

	/// <summary>
	/// Gives the small icon: the drawable of the options, or the icon of the app.
	/// </summary>
	/// <param name="context">The context of the app.</param>
	/// <param name="options">The options.</param>
	/// <returns>The id of the resource.</returns>
	private static int SmallIcon(Context context, BackgroundTransferOptions options)
	{
		if (!string.IsNullOrEmpty(options.Android.SmallIcon))
		{
			int id = context.Resources?.GetIdentifier(options.Android.SmallIcon, "drawable", context.PackageName) ?? 0;
			if (id != 0)
			{
				return id;
			}
		}

		return context.ApplicationInfo?.Icon ?? global::Android.Resource.Drawable.StatSysDownload;
	}
}

/// <summary>
/// The notification of the transfers in progress while a worker runs: the worker in the foreground (when the system
/// allows it: Android 12+ refuses it to an app in the background, then the work goes on as a normal job), updated at most
/// once a second.
/// </summary>
/// <param name="worker">The worker.</param>
/// <param name="coordinator">The coordinator.</param>
/// <param name="options">The options.</param>
/// <param name="logger">The log.</param>
internal sealed class TransferWorkerNotifications(TransferWorker worker, TransferCoordinator coordinator, BackgroundTransferOptions options, ILogger logger)
{
	/// <summary>
	/// The least time between two updates.
	/// </summary>
	private static readonly TimeSpan UpdateInterval = TimeSpan.FromSeconds(1);

	/// <summary>
	/// The lock of the updates.
	/// </summary>
	private readonly object gate = new();

	/// <summary>
	/// When the notification was updated last.
	/// </summary>
	private DateTimeOffset lastUpdate = DateTimeOffset.MinValue;

	/// <summary>
	/// Whether the worker is in the foreground.
	/// </summary>
	private bool foreground;

	/// <summary>
	/// Whether the worker was put in the foreground (or tried).
	/// </summary>
	private bool foregroundAsked;

	/// <summary>
	/// Follows the transfers, and puts the worker in the foreground when one can move bytes now or as soon as one starts
	/// (a work with nothing to move, e.g. only waiting for a pause, shows no notification).
	/// </summary>
	public void Start()
	{
		coordinator.TransferUpdated += this.OnTransferUpdated;
		if (coordinator.HasStartableWork())
		{
			this.GoForeground();
		}
	}

	/// <summary>
	/// Stops following the transfers (the notification goes with the end of the work).
	/// </summary>
	public void Stop() => coordinator.TransferUpdated -= this.OnTransferUpdated;

	/// <summary>
	/// A transfer changed: the notification is updated, at most once a second.
	/// </summary>
	/// <param name="sender">The coordinator.</param>
	/// <param name="e">The transfer.</param>
	private void OnTransferUpdated(object? sender, TransferInfo e)
	{
		if (e.State == TransferState.Running)
		{
			this.GoForeground();
		}

		if (!this.foreground)
		{
			return;
		}

		lock (this.gate)
		{
			DateTimeOffset now = DateTimeOffset.UtcNow;
			if (now - this.lastUpdate < UpdateInterval)
			{
				return;
			}

			this.lastUpdate = now;
		}

		try
		{
			ForegroundInfo info = this.CreateInfo();
			NotificationManagerCompat.From(global::Android.App.Application.Context)?.Notify(info.NotificationId, info.Notification);
		}
		catch (Exception exception) when (exception is Java.Lang.Exception or InvalidOperationException)
		{
			logger.LogDebug(exception, "The notification of the transfers could not be updated");
		}
	}

	/// <summary>
	/// Puts the worker in the foreground, once (when the system allows it: Android 12+ refuses it to an app in the
	/// background, then the work goes on as a normal job).
	/// </summary>
	private void GoForeground()
	{
		lock (this.gate)
		{
			if (this.foregroundAsked)
			{
				return;
			}

			this.foregroundAsked = true;
		}

		try
		{
			worker.SetForegroundAsync(this.CreateInfo())?.Get();
			this.foreground = true;
		}
		catch (Exception exception) when (exception is Java.Lang.Exception or InvalidOperationException)
		{
			// The work goes on as a job, stopped and restarted by the system
			logger.LogInformation(exception, "The transfers run without the foreground service");
		}
	}

	/// <summary>
	/// Builds the notification of the transfers running.
	/// </summary>
	/// <returns>The information of the foreground.</returns>
	private ForegroundInfo CreateInfo()
	{
		Context context = global::Android.App.Application.Context;
		IReadOnlyList<TransferInfo> active = coordinator.GetActiveInfos();
		TransferNotification content = this.ContentOfTheApp(active) ?? DefaultContent(context, active);
		NotificationCompat.Builder builder = AndroidNotifications.Create(context, options, false, content.Title, content.Text);
		long done = active.Sum(t => t.Progress.BytesTransferred);
		long total = active.Sum(t => t.Progress.TotalBytes ?? 0);
		bool known = active.Count > 0 && active.All(t => t.Progress.TotalBytes is > 0);
		builder.SetProgress(100, known && total > 0 ? (int)(done * 100 / total) : 0, !known);
		Notification notification = builder.Build()!;
		int id = options.Android.ProgressNotificationId;
		return OperatingSystem.IsAndroidVersionAtLeast(29)
			? new ForegroundInfo(id, notification, (int)ForegroundService.TypeDataSync)
			: new ForegroundInfo(id, notification);
	}

	/// <summary>
	/// Gives the notification written by the app. An error of its code does not stop the transfers: the notification of the
	/// library is shown.
	/// </summary>
	/// <param name="active">The transfers running or waiting.</param>
	/// <returns>The notification, or <see langword="null"/> for the one of the library.</returns>
	private TransferNotification? ContentOfTheApp(IReadOnlyList<TransferInfo> active)
	{
		try
		{
			return options.ProgressNotification?.Invoke(active);
		}
		catch (Exception exception)
		{
			logger.LogError(exception, "The app could not write the notification of the transfers");
			return null;
		}
	}

	/// <summary>
	/// Gives a notification without words: the title of the first transfer, the percent and how many are left.
	/// </summary>
	/// <param name="context">The context of the app.</param>
	/// <param name="active">The transfers running or waiting.</param>
	/// <returns>The notification.</returns>
	private static TransferNotification DefaultContent(Context context, IReadOnlyList<TransferInfo> active)
	{
		TransferInfo? first = active.FirstOrDefault(t => t.State == TransferState.Running) ?? active.FirstOrDefault();
		string title = first?.Request.Title ?? AndroidNotifications.AppName(context);
		string percent = first?.Progress.Fraction is double f ? $"{f:P0}" : "…";
		return new TransferNotification(title, active.Count > 1 ? $"{percent} · 1/{active.Count}" : percent);
	}
}

/// <summary>
/// The notifications of the outcomes on Android, on their channel; while the app is on screen only those that ask it.
/// </summary>
/// <param name="options">The options.</param>
internal sealed class AndroidTransferNotifier(BackgroundTransferOptions options) : ITransferNotifier
{
	/// <summary>
	/// Shows a notification of an outcome.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="notification">The notification.</param>
	public void Show(string id, TransferNotification notification)
	{
		bool onScreen = AndroidX.Lifecycle.ProcessLifecycleOwner.Get().Lifecycle.CurrentState.IsAtLeast(AndroidX.Lifecycle.Lifecycle.State.Started!);
		if (onScreen && !notification.ShowInForeground)
		{
			return;
		}

		Context context = global::Android.App.Application.Context;
		NotificationCompat.Builder builder = AndroidNotifications.Create(context, options, true, notification.Title, notification.Text);
		builder.SetStyle(new NotificationCompat.BigTextStyle().BigText(notification.Text));
		NotificationManagerCompat.From(context)?.Notify(id, options.Android.ProgressNotificationId + 1, builder.Build()!);
	}
}
