// --------------------------------------------------------------------------------------------------------------------
// File:        TransferMonitor.cs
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

using System.Collections.ObjectModel;

namespace Plugin.Maui.BackgroundTransfer;

/// <summary>
/// The transfers as a collection a page can bind (e.g. to a <c>CollectionView</c>): it starts from those of the manager
/// and follows them, with the changes applied on the thread of the interface.
/// </summary>
/// <remarks>
/// Each item is a <see cref="TransferInfo"/> replaced at every change (state, progress at most a few times per second).
/// Dispose the monitor when the page goes, so it stops following the manager.
/// </remarks>
public sealed class TransferMonitor : IDisposable
{
	/// <summary>
	/// The manager.
	/// </summary>
	private readonly IBackgroundTransferManager manager;

	/// <summary>
	/// The thread of the interface.
	/// </summary>
	private readonly IDispatcher dispatcher;

	/// <summary>
	/// Whether the ended transfers are removed from the collection.
	/// </summary>
	private readonly bool removeFinished;

	/// <summary>
	/// Initializes a new instance of the <see cref="TransferMonitor"/> class.
	/// </summary>
	/// <param name="manager">The manager.</param>
	/// <param name="dispatcher">The thread of the interface.</param>
	/// <param name="removeFinished">Whether the ended transfers leave the collection (default <see langword="false"/>).</param>
	public TransferMonitor(IBackgroundTransferManager manager, IDispatcher dispatcher, bool removeFinished = false)
	{
		this.manager = manager ?? throw new ArgumentNullException(nameof(manager));
		this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
		this.removeFinished = removeFinished;
		this.manager.TransferUpdated += this.OnUpdated;
		_ = this.LoadAsync();
	}

	/// <summary>
	/// Gets the transfers, in the order they were enqueued.
	/// </summary>
	public ObservableCollection<TransferInfo> Transfers { get; } = [];

	/// <summary>
	/// Stops following the manager.
	/// </summary>
	public void Dispose() => this.manager.TransferUpdated -= this.OnUpdated;

	/// <summary>
	/// Fills the collection with the transfers of the manager.
	/// </summary>
	/// <returns>A task that completes when filled.</returns>
	private async Task LoadAsync()
	{
		IReadOnlyList<TransferInfo> all = await this.manager.GetAllAsync().ConfigureAwait(false);
		this.dispatcher.Dispatch(() =>
		{
			foreach (TransferInfo info in all)
			{
				this.Apply(info);
			}
		});
	}

	/// <summary>
	/// A transfer changed: applied on the thread of the interface.
	/// </summary>
	/// <param name="sender">The manager.</param>
	/// <param name="e">The transfer.</param>
	private void OnUpdated(object? sender, TransferInfo e) => this.dispatcher.Dispatch(() => this.Apply(e));

	/// <summary>
	/// Puts a transfer in the collection, in place of its previous state.
	/// </summary>
	/// <param name="info">The transfer.</param>
	private void Apply(TransferInfo info)
	{
		int index = -1;
		for (int i = 0; i < this.Transfers.Count; i++)
		{
			if (this.Transfers[i].Id == info.Id)
			{
				index = i;
				break;
			}
		}

		if (this.removeFinished && info.State.IsFinished())
		{
			if (index >= 0)
			{
				this.Transfers.RemoveAt(index);
			}

			return;
		}

		if (index >= 0)
		{
			this.Transfers[index] = info;
		}
		else
		{
			this.Transfers.Add(info);
		}
	}
}
