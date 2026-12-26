// --------------------------------------------------------------------------------------------------------------------
// File:        TransferSessionDelegate.cs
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

namespace Plugin.Maui.BackgroundTransfer.Platforms.iOS;

/// <summary>
/// The delegate of the background session: hands every event to the platform.
/// </summary>
/// <param name="platform">The platform.</param>
internal sealed class TransferSessionDelegate(IosTransferPlatform platform) : NSUrlSessionDownloadDelegate
{
	/// <summary>
	/// A download ended: its file is moved now.
	/// </summary>
	/// <param name="session">The session.</param>
	/// <param name="downloadTask">The task.</param>
	/// <param name="location">The file of the system.</param>
	public override void DidFinishDownloading(NSUrlSession session, NSUrlSessionDownloadTask downloadTask, NSUrl location)
		=> platform.OnDownloaded(downloadTask, location);

	/// <summary>
	/// Bytes received by a download.
	/// </summary>
	/// <param name="session">The session.</param>
	/// <param name="downloadTask">The task.</param>
	/// <param name="bytesWritten">The bytes of this part.</param>
	/// <param name="totalBytesWritten">The bytes received.</param>
	/// <param name="totalBytesExpectedToWrite">The bytes to receive, or a negative value.</param>
	public override void DidWriteData(NSUrlSession session, NSUrlSessionDownloadTask downloadTask, long bytesWritten, long totalBytesWritten, long totalBytesExpectedToWrite)
		=> platform.OnReceived(downloadTask, totalBytesWritten, totalBytesExpectedToWrite);

	/// <summary>
	/// Bytes sent by a request.
	/// </summary>
	/// <param name="session">The session.</param>
	/// <param name="task">The task.</param>
	/// <param name="bytesSent">The bytes of this part.</param>
	/// <param name="totalBytesSent">The bytes sent.</param>
	/// <param name="totalBytesExpectedToSend">The bytes to send.</param>
	public override void DidSendBodyData(NSUrlSession session, NSUrlSessionTask task, long bytesSent, long totalBytesSent, long totalBytesExpectedToSend)
	{
		if (task is NSUrlSessionDownloadTask)
		{
			platform.OnRequestSent(task, totalBytesSent, totalBytesExpectedToSend);
		}
		else
		{
			platform.OnSent(task, totalBytesSent, totalBytesExpectedToSend);
		}
	}

	/// <summary>
	/// A task ended.
	/// </summary>
	/// <param name="session">The session.</param>
	/// <param name="task">The task.</param>
	/// <param name="error">The error, or <see langword="null"/>.</param>
	public override void DidCompleteWithError(NSUrlSession session, NSUrlSessionTask task, NSError? error)
		=> platform.OnCompleted(task, error);

	/// <summary>
	/// A task waits for a network (not called for background sessions, which always wait: kept for a session that is
	/// not one).
	/// </summary>
	/// <param name="session">The session.</param>
	/// <param name="task">The task.</param>
	public override void TaskIsWaitingForConnectivity(NSUrlSession session, NSUrlSessionTask task)
		=> platform.OnWaitingForConnectivity(task);

	/// <summary>
	/// The system delivered every event of the session.
	/// </summary>
	/// <param name="session">The session.</param>
	public override void DidFinishEventsForBackgroundSession(NSUrlSession session)
		=> platform.OnBackgroundEventsFinished();

	/// <summary>
	/// A part of the response of an upload.
	/// </summary>
	/// <param name="session">The session.</param>
	/// <param name="dataTask">The task.</param>
	/// <param name="data">The bytes.</param>
	[Export("URLSession:dataTask:didReceiveData:")]
	public void DidReceiveData(NSUrlSession session, NSUrlSessionDataTask dataTask, NSData data)
		=> platform.OnData(dataTask, data);
}
