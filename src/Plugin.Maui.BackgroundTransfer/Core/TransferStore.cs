// --------------------------------------------------------------------------------------------------------------------
// File:        TransferStore.cs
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

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Plugin.Maui.BackgroundTransfer.Core;

/// <summary>
/// The records of the transfers on file, one per transfer, written whole through a temporary file (a crash never leaves
/// half a record). Safe from more threads.
/// </summary>
/// <param name="folder">The folder of the records.</param>
internal sealed class TransferStore(string folder)
{
	/// <summary>
	/// The end of the name of the file, next to the one of a download, with the body of an error status.
	/// </summary>
	internal const string ErrorSuffix = ".error";

	/// <summary>
	/// The name of the folder of the records, when the app sets none.
	/// </summary>
	internal const string DefaultFolderName = "background-transfers";

	/// <summary>
	/// The name of the folder of the responses, in the one of the records.
	/// </summary>
	internal const string ResponsesFolderName = "responses";

	/// <summary>
	/// The lock of the files.
	/// </summary>
	private readonly object gate = new();

	/// <summary>
	/// Gets the folder of the records.
	/// </summary>
	public string Folder { get; } = folder;

	/// <summary>
	/// Gets the folder of the responses of the library (uploads without a response file of the app).
	/// </summary>
	public string ResponsesFolder => Path.Combine(this.Folder, ResponsesFolderName);

	/// <summary>
	/// Gets a value indicating whether the last read left out records that could not be read then.
	/// </summary>
	public bool HasUnread { get; private set; }

	/// <summary>
	/// Reads every record; the damaged ones are deleted.
	/// </summary>
	/// <returns>The records.</returns>
	public List<TransferRecord> LoadAll()
	{
		List<TransferRecord> records = [];
		lock (this.gate)
		{
			this.HasUnread = false;
			if (!Directory.Exists(this.Folder))
			{
				return records;
			}

			foreach (string file in Directory.EnumerateFiles(this.Folder, "*.json"))
			{
				try
				{
					if (JsonSerializer.Deserialize(File.ReadAllBytes(file), TransferJsonContext.Default.TransferRecord) is TransferRecord record)
					{
						records.Add(record);
						continue;
					}
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
				{
					// Not readable now (e.g. the device not unlocked yet after its start): kept for later
					this.HasUnread = true;
					continue;
				}
				catch (Exception exception) when (exception is JsonException or NotSupportedException)
				{
					// A record written by another version or damaged: it cannot be followed
				}

				TryDelete(file);
			}
		}

		return records;
	}

	/// <summary>
	/// Writes a record.
	/// </summary>
	/// <param name="record">The record.</param>
	public void Save(TransferRecord record)
	{
		byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(record, TransferJsonContext.Default.TransferRecord);
		lock (this.gate)
		{
			Directory.CreateDirectory(this.Folder);
			string path = this.PathOf(record.Id);
			string temporary = path + ".tmp";
			File.WriteAllBytes(temporary, bytes);
			File.Move(temporary, path, true);
		}
	}

	/// <summary>
	/// Deletes a record.
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	public void Delete(string id)
	{
		lock (this.gate)
		{
			TryDelete(this.PathOf(id));
		}
	}

	/// <summary>
	/// Moves the records of a previous version of the library to their new folder, once.
	/// </summary>
	/// <param name="from">The folder of the previous version.</param>
	/// <param name="to">The new folder, on the same volume.</param>
	/// <returns>The folder to use: the previous one when it could not be moved (tried again at the next start).</returns>
	internal static string MoveFolder(string from, string to)
	{
		if (!Directory.Exists(from) || Directory.Exists(to))
		{
			return to;
		}

		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(to)!);
			Directory.Move(from, to);
			return to;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return from;
		}
	}

	/// <summary>
	/// Deletes a file, when there.
	/// </summary>
	/// <param name="path">The file.</param>
	internal static void TryDelete(string? path)
	{
		if (string.IsNullOrEmpty(path))
		{
			return;
		}

		try
		{
			File.Delete(path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			// Left there: deleted at the next forget
		}
	}

	/// <summary>
	/// Gives the file of a record: the hash of the id (any id is a valid file name).
	/// </summary>
	/// <param name="id">The id of the transfer.</param>
	/// <returns>The file.</returns>
	private string PathOf(string id) => Path.Combine(this.Folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))) + ".json");
}
