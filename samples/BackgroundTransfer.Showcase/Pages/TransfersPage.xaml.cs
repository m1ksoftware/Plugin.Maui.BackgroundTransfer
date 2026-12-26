// --------------------------------------------------------------------------------------------------------------------
// File:        TransfersPage.xaml.cs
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

using System.Collections.ObjectModel;
using System.Globalization;
using Plugin.Maui.BackgroundTransfer;

namespace BackgroundTransfer.Showcase.Pages;

/// <summary>
/// The transfers of the sample: uploads and downloads with the sample server on the Mac, followed with a
/// <see cref="TransferMonitor"/>.
/// </summary>
public partial class TransfersPage : ContentPage
{
	/// <summary>
	/// The transfers.
	/// </summary>
	private readonly IBackgroundTransferManager manager;

	/// <summary>
	/// The transfers as a collection.
	/// </summary>
	private readonly TransferMonitor monitor;

	/// <summary>
	/// Whether the permission of the notifications was asked.
	/// </summary>
	private bool permissionAsked;

	/// <summary>
	/// Initializes a new instance of the <see cref="TransfersPage"/> class.
	/// </summary>
	public TransfersPage()
	{
		InitializeComponent();
		this.manager = IPlatformApplication.Current!.Services.GetRequiredService<IBackgroundTransferManager>();
		this.monitor = new TransferMonitor(this.manager, this.Dispatcher);
		ServerEntry.Text = DeviceInfo.Platform == DevicePlatform.Android ? "http://10.0.2.2:5099/" : "http://localhost:5099/";
		BindingContext = this;
	}

	/// <summary>
	/// Gets the transfers.
	/// </summary>
	public ObservableCollection<TransferInfo> Transfers => this.monitor.Transfers;

	/// <summary>
	/// Starts the transfers asked by the environment variable <c>TRANSFER_DEMO</c> (e.g. <c>upload,slow</c>), once: checks on
	/// simulators without a finger (<c>SIMCTL_CHILD_TRANSFER_DEMO=upload,slow xcrun simctl launch …</c>).
	/// </summary>
	protected override void OnAppearing()
	{
		base.OnAppearing();
		string? demo = Environment.GetEnvironmentVariable("TRANSFER_DEMO");
		Environment.SetEnvironmentVariable("TRANSFER_DEMO", null);

		// Without a finger nobody answers the request of the permission: not asked
		this.permissionAsked |= !string.IsNullOrEmpty(demo);
		foreach (string item in (demo ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			switch (item)
			{
				case "upload":
					this.OnUploadClicked(this, EventArgs.Empty);
					break;
				case "download":
					this.OnDownloadClicked(this, EventArgs.Empty);
					break;
				case "slow":
					this.OnSlowDownloadClicked(this, EventArgs.Empty);
					break;
				case "busy":
					this.OnBusyClicked(this, EventArgs.Empty);
					break;
				case "token":
					this.OnExpiredTokenClicked(this, EventArgs.Empty);
					break;
				case "empty":
					_ = this.UploadAsync("empty-upload", "empty-answer.bin", null);
					break;
				case "form":
					this.OnFormClicked(this, EventArgs.Empty);
					break;
				case "resumable":
					this.OnResumableClicked(this, EventArgs.Empty);
					break;
				case "chunks":
					_ = this.UploadAsync("files", "chunks-20mb.bin", null, resumable: new ResumableUpload { ChunkSize = 5 << 20 });
					break;
				case "resumable-pause":
					_ = this.PauseAndResumeUploadAsync();
					break;
				case "pause":
					_ = this.PauseAndResumeAsync();
					break;
			}
		}
	}

	/// <summary>
	/// A slow download paused after a few seconds and resumed: it goes on from the bytes received.
	/// </summary>
	/// <returns>A task.</returns>
	private async Task PauseAndResumeAsync()
	{
		TransferRequest request = this.Download("slow-download", "paused-20mb.bin");
		await this.EnqueueAsync(request);
		await Task.Delay(TimeSpan.FromSeconds(6));
		await this.manager.PauseAsync(request.Id);
		await Task.Delay(TimeSpan.FromSeconds(2));
		await this.manager.ResumeAsync(request.Id);
	}

	/// <summary>
	/// A resumable upload paused after a few seconds and resumed: it goes on from the bytes the server has.
	/// </summary>
	/// <returns>A task.</returns>
	private async Task PauseAndResumeUploadAsync()
	{
		string id = await this.UploadAsync("files", "paused-upload-20mb.bin", null, resumable: new());
		await Task.Delay(TimeSpan.FromSeconds(5));
		await this.manager.PauseAsync(id);
		await Task.Delay(TimeSpan.FromSeconds(2));
		await this.manager.ResumeAsync(id);
	}

	/// <summary>
	/// "Form": the file sent as a part of a form, with a field.
	/// </summary>
	/// <param name="sender">The button.</param>
	/// <param name="e">Nothing.</param>
	private async void OnFormClicked(object? sender, EventArgs e)
		=> await this.UploadAsync("form", "form-20mb.bin", null, new MultipartForm { FileFieldName = "photo", FileName = "photo.bin", Fields = new Dictionary<string, string> { ["album"] = "42" } });

	/// <summary>
	/// "Resumable upload": the file sent with the tus protocol, slowly: pause it, close the app or the server, and it goes
	/// on from where it was.
	/// </summary>
	/// <param name="sender">The button.</param>
	/// <param name="e">Nothing.</param>
	private async void OnResumableClicked(object? sender, EventArgs e)
		=> await this.UploadAsync("files", "resumable-20mb.bin", null, resumable: new());

	/// <summary>
	/// "Upload 20 MB": a file of 20 MB sent to the server, which answers with its length and hash.
	/// </summary>
	/// <param name="sender">The button.</param>
	/// <param name="e">Nothing.</param>
	private async void OnUploadClicked(object? sender, EventArgs e)
		=> await this.UploadAsync("upload", "upload-20mb.bin", null);

	/// <summary>
	/// "Expired token": the same upload with an old token: the server answers 401, <see cref="SampleTransferHandler"/>
	/// renews the token and the upload goes on.
	/// </summary>
	/// <param name="sender">The button.</param>
	/// <param name="e">Nothing.</param>
	private async void OnExpiredTokenClicked(object? sender, EventArgs e)
		=> await this.UploadAsync("secure-upload", "report-20mb.bin", "Bearer 0");

	/// <summary>
	/// Sends a file of 20 MB, created the first time.
	/// </summary>
	/// <param name="path">The path of the server.</param>
	/// <param name="title">The title.</param>
	/// <param name="authorization">The authorization, or <see langword="null"/>.</param>
	/// <param name="form">The form around the file, or <see langword="null"/>.</param>
	/// <param name="resumable">How to resume it, or <see langword="null"/>.</param>
	/// <returns>The id of the transfer.</returns>
	private async Task<string> UploadAsync(string path, string title, string? authorization, MultipartForm? form = null, ResumableUpload? resumable = null)
	{
		string file = Path.Combine(FileSystem.CacheDirectory, "upload-20mb.bin");
		if (!File.Exists(file))
		{
			await Task.Run(() =>
			{
				// Under another name until complete: a second upload must not send a file half written
				string temporary = file + "." + Guid.NewGuid().ToString("N");
				using (FileStream stream = File.Create(temporary))
				{
					var random = new Random(42);
					byte[] buffer = new byte[1 << 20];
					for (int i = 0; i < 20; i++)
					{
						random.NextBytes(buffer);
						stream.Write(buffer);
					}
				}

				File.Move(temporary, file, true);
			});
		}

		string id = NewId("up");
		await this.EnqueueAsync(new TransferRequest(id, TransferKind.Upload, this.At(path))
		{
			Multipart = form,
			Resumable = resumable,
			BodyFilePath = file,
			ContentType = "application/octet-stream",
			Title = title,
			Headers = authorization == null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Authorization"] = authorization },
		});
		return id;
	}

	/// <summary>
	/// "Download 20 MB": a file of the server, resumed after an interruption.
	/// </summary>
	/// <param name="sender">The button.</param>
	/// <param name="e">Nothing.</param>
	private async void OnDownloadClicked(object? sender, EventArgs e)
		=> await this.EnqueueAsync(this.Download("download", "download-20mb.bin"));

	/// <summary>
	/// "Slow download": the same file at 200 KB/s, to leave the app while it runs.
	/// </summary>
	/// <param name="sender">The button.</param>
	/// <param name="e">Nothing.</param>
	private async void OnSlowDownloadClicked(object? sender, EventArgs e)
		=> await this.EnqueueAsync(this.Download("slow-download", "slow-20mb.bin"));

	/// <summary>
	/// "Busy server": answers 503 twice, then the file: the transfer retries by itself.
	/// </summary>
	/// <param name="sender">The button.</param>
	/// <param name="e">Nothing.</param>
	private async void OnBusyClicked(object? sender, EventArgs e)
		=> await this.EnqueueAsync(this.Download("busy?key=" + Guid.NewGuid().ToString("N"), "busy.bin"));

	/// <summary>
	/// "Clear ended": the transfers ended are forgotten.
	/// </summary>
	/// <param name="sender">The button.</param>
	/// <param name="e">Nothing.</param>
	private async void OnClearClicked(object? sender, EventArgs e)
	{
		foreach (TransferInfo info in await this.manager.GetAllAsync())
		{
			if (info.State.IsFinished())
			{
				await this.manager.ForgetAsync(info.Id);
				this.Transfers.Remove(this.Transfers.FirstOrDefault(t => t.Id == info.Id)!);
			}
		}
	}

	/// <summary>
	/// "Pause".
	/// </summary>
	/// <param name="sender">The button.</param>
	/// <param name="e">Nothing.</param>
	private async void OnPauseClicked(object? sender, EventArgs e) => await this.manager.PauseAsync(IdOf(sender));

	/// <summary>
	/// "Resume".
	/// </summary>
	/// <param name="sender">The button.</param>
	/// <param name="e">Nothing.</param>
	private async void OnResumeClicked(object? sender, EventArgs e) => await this.manager.ResumeAsync(IdOf(sender));

	/// <summary>
	/// "Cancel".
	/// </summary>
	/// <param name="sender">The button.</param>
	/// <param name="e">Nothing.</param>
	private async void OnCancelClicked(object? sender, EventArgs e) => await this.manager.CancelAsync(IdOf(sender));

	/// <summary>
	/// Gives the id of the transfer of a button.
	/// </summary>
	/// <param name="sender">The button.</param>
	/// <returns>The id.</returns>
	private static string IdOf(object? sender) => (sender as Button)?.CommandParameter as string ?? string.Empty;

	/// <summary>
	/// Gives a new id of a transfer.
	/// </summary>
	/// <param name="prefix">The start of the id.</param>
	/// <returns>The id.</returns>
	private static string NewId(string prefix) => $"{prefix}-{DateTime.Now:HHmmss}-{Guid.NewGuid():N}";

	/// <summary>
	/// Gives a download of the server to a file of the app.
	/// </summary>
	/// <param name="path">The path of the server.</param>
	/// <param name="title">The title and name of the file.</param>
	/// <returns>The request.</returns>
	private TransferRequest Download(string path, string title)
	{
		string id = NewId("down");
		return new TransferRequest(id, TransferKind.Download, this.At(path))
		{
			ResponseFilePath = Path.Combine(FileSystem.AppDataDirectory, "downloads", id + "-" + title),
			Title = title,
		};
	}

	/// <summary>
	/// Gives an address of the server.
	/// </summary>
	/// <param name="path">The path.</param>
	/// <returns>The address.</returns>
	private Uri At(string path) => new(new Uri(ServerEntry.Text?.Trim() ?? string.Empty), path);

	/// <summary>
	/// Enqueues a transfer, asking the permission of the notifications the first time.
	/// </summary>
	/// <param name="request">The transfer.</param>
	/// <returns>A task.</returns>
	private async Task EnqueueAsync(TransferRequest request)
	{
		if (!this.permissionAsked)
		{
			this.permissionAsked = true;
			await BackgroundTransferPlatform.RequestNotificationPermissionAsync();
		}

		await this.manager.EnqueueAsync(request);
	}
}

/// <summary>
/// The line of a transfer: state, bytes, speed, time left, error.
/// </summary>
public sealed class TransferTextConverter : IValueConverter
{
	/// <summary>
	/// Gives the line.
	/// </summary>
	/// <param name="value">The transfer.</param>
	/// <param name="targetType">Text.</param>
	/// <param name="parameter">Not used.</param>
	/// <param name="culture">The culture.</param>
	/// <returns>The line.</returns>
	public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
	{
		if (value is not TransferInfo info)
		{
			return string.Empty;
		}

		TransferProgress p = info.Progress;
		string bytes = p.TotalBytes is long total ? $"{p.BytesTransferred / 1048576.0:0.0} / {total / 1048576.0:0.0} MB" : $"{p.BytesTransferred / 1048576.0:0.0} MB";
		string speed = p.BytesPerSecond > 0 ? $" · {p.BytesPerSecond / 1024:0} KB/s" : string.Empty;
		string left = p.EstimatedTimeLeft is TimeSpan t ? $" · {t:mm\\:ss} left" : string.Empty;
		string error = info.Error != null && !info.State.Equals(TransferState.Completed) ? $" · {info.Error.Kind}" : string.Empty;
		string attempt = info.Attempt > 1 ? $" · attempt {info.Attempt}" : string.Empty;
		return $"{info.State} · {bytes}{speed}{left}{attempt}{error}";
	}

	/// <summary>
	/// Not supported.
	/// </summary>
	/// <param name="value">The value.</param>
	/// <param name="targetType">The type.</param>
	/// <param name="parameter">Not used.</param>
	/// <param name="culture">The culture.</param>
	/// <returns>Nothing.</returns>
	public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>
/// The part moved of a transfer, for a progress bar.
/// </summary>
public sealed class TransferFractionConverter : IValueConverter
{
	/// <summary>
	/// Gives the part moved.
	/// </summary>
	/// <param name="value">The transfer.</param>
	/// <param name="targetType">Number.</param>
	/// <param name="parameter">Not used.</param>
	/// <param name="culture">The culture.</param>
	/// <returns>From 0 to 1.</returns>
	public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
		=> value is TransferInfo info ? (info.State == TransferState.Completed ? 1d : info.Progress.Fraction ?? 0d) : 0d;

	/// <summary>
	/// Not supported.
	/// </summary>
	/// <param name="value">The value.</param>
	/// <param name="targetType">The type.</param>
	/// <param name="parameter">Not used.</param>
	/// <param name="culture">The culture.</param>
	/// <returns>Nothing.</returns>
	public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
