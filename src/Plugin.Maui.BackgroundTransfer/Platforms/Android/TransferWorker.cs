// --------------------------------------------------------------------------------------------------------------------
// File:        TransferWorker.cs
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

using Android.Content;
using Android.Runtime;
using AndroidX.Work;
using Microsoft.Extensions.DependencyInjection;
using Plugin.Maui.BackgroundTransfer.Core;

namespace Plugin.Maui.BackgroundTransfer.Platforms.Android;

/// <summary>
/// The work of WorkManager that runs the queue of the transfers: the Java name is fixed, so the work enqueued by a
/// version of the app runs also after an update.
/// </summary>
[Register("plugin/maui/backgroundtransfer/TransferWorker")]
public sealed class TransferWorker : Worker
{
	/// <summary>
	/// Stops the transfers when WorkManager stops the work.
	/// </summary>
	private readonly CancellationTokenSource stop = new();

	/// <summary>
	/// Initializes a new instance of the <see cref="TransferWorker"/> class, from WorkManager.
	/// </summary>
	/// <param name="context">The context of the app.</param>
	/// <param name="workerParams">The parameters of the work.</param>
	public TransferWorker(Context context, WorkerParameters workerParams)
		: base(context, workerParams)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="TransferWorker"/> class, from Java.
	/// </summary>
	/// <param name="javaReference">The Java object.</param>
	/// <param name="transfer">Who owns the reference.</param>
	private TransferWorker(IntPtr javaReference, JniHandleOwnership transfer)
		: base(javaReference, transfer)
	{
	}

	/// <summary>
	/// Runs the queue, on a thread of WorkManager.
	/// </summary>
	/// <returns>Success (the next run is enqueued by the queue when needed), or retry when the app is not built yet or the
	/// worker before did not end.</returns>
	public override Result DoWork()
	{
		if (IPlatformApplication.Current?.Services.GetService<TransferCoordinator>() is not TransferCoordinator coordinator)
		{
			// The app is not built yet: WorkManager tries again later
			return Result.InvokeRetry()!;
		}

		if (BackgroundTransferPlatform.Current is not AndroidTransferPlatform platform)
		{
			coordinator.EnsureStarted();
			return Result.InvokeSuccess()!;
		}

		// Present before the coordinator starts: its first signal wakes this worker instead of replacing it
		using IDisposable lease = platform.EnterWorker();
		coordinator.EnsureStarted();
		return platform.RunWorker(this, lease, this.stop.Token) ? Result.InvokeSuccess()! : Result.InvokeRetry()!;
	}

	/// <summary>
	/// WorkManager stops the work: the transfers stop and start again at the next run.
	/// </summary>
	public override void OnStopped()
	{
		this.stop.Cancel();
		base.OnStopped();
	}
}
