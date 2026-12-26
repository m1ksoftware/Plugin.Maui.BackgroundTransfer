// --------------------------------------------------------------------------------------------------------------------
// File:        InProcessTransferPlatform.cs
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
/// The transfers moved by the managed engine in the process, for as long as the app runs: the platforms without
/// background transfers of their own, and the tests.
/// </summary>
/// <param name="runner">The engine.</param>
/// <param name="network">The network.</param>
/// <param name="time">The clock.</param>
internal sealed class InProcessTransferPlatform(ManagedTransferRunner runner, INetworkStatus network, TimeProvider time) : ITransferPlatform, IAsyncDisposable
{
	/// <summary>
	/// Stops the loop.
	/// </summary>
	private readonly CancellationTokenSource stop = new();

	/// <summary>
	/// The loop, once started.
	/// </summary>
	private ManagedTransferLoop? loop;

	/// <summary>
	/// The task of the loop.
	/// </summary>
	private Task? running;

	/// <summary>
	/// Gets a value indicating whether the attempts die with the process: yes.
	/// </summary>
	public bool AttemptsDieWithProcess => true;

	/// <summary>
	/// Starts the loop.
	/// </summary>
	/// <param name="coordinator">The coordinator.</param>
	public void Start(TransferCoordinator coordinator)
	{
		this.loop = new ManagedTransferLoop(coordinator, runner, network, time);
		this.running = Task.Run(() => this.loop.RunAsync(this.stop.Token, false));
	}

	/// <summary>
	/// Wakes the loop up.
	/// </summary>
	/// <param name="atStart">Not used: no run is planned by the system.</param>
	public void Kick(bool atStart = false) => this.loop?.Wake();

	/// <summary>
	/// Stops the attempt of a transfer.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <param name="keepPartial">Whether a download keeps what it received.</param>
	/// <returns>A task that completes when stopped.</returns>
	public Task StopAttemptAsync(string id, bool keepPartial) => this.loop?.StopAsync(id) ?? Task.CompletedTask;

	/// <summary>
	/// Stops the loop and waits for it.
	/// </summary>
	/// <returns>A task that completes when stopped.</returns>
	public async ValueTask DisposeAsync()
	{
		await this.stop.CancelAsync().ConfigureAwait(false);
		if (this.running != null)
		{
			try
			{
				await this.running.ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				// Stopped
			}
		}

		this.stop.Dispose();
	}
}
