// --------------------------------------------------------------------------------------------------------------------
// File:        PathRoots.cs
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
/// The folders of the app (data, cache, and on iOS its whole container) that the paths of the records are kept relative to: the container of an iOS app
/// moves at its updates, so an absolute path saved before would not exist anymore.
/// </summary>
/// <param name="appData">The folder of the data of the app, or <see langword="null"/>.</param>
/// <param name="cache">The folder of the cache of the app, or <see langword="null"/>.</param>
/// <param name="responses">The folder of the responses of the library, or <see langword="null"/>.</param>
/// <param name="home">The container of the app, with the folders that are not under the others (iOS: <c>Documents</c>,
/// <c>tmp</c>), or <see langword="null"/>.</param>
internal sealed class PathRoots(string? appData, string? cache, string? responses = null, string? home = null)
{
	/// <summary>
	/// The mark of a response of the library: its folder is not always in the data of the app.
	/// </summary>
	private const string ResponsesMark = "{responses}";

	/// <summary>
	/// The start of the responses saved when the folder of the library was always in the data of the app.
	/// </summary>
	private const string OldResponses = AppDataMark + "/" + TransferStore.DefaultFolderName + "/" + TransferStore.ResponsesFolderName + "/";

	/// <summary>
	/// The mark of a path in the data of the app.
	/// </summary>
	private const string AppDataMark = "{appdata}";

	/// <summary>
	/// The mark of a path in the cache of the app.
	/// </summary>
	private const string CacheMark = "{cache}";

	/// <summary>
	/// The mark of a path in the container of the app.
	/// </summary>
	private const string HomeMark = "{home}";

	/// <summary>
	/// The folder of the data, with a separator at the end.
	/// </summary>
	private readonly string? appData = Normalize(appData);

	/// <summary>
	/// The folder of the cache, with a separator at the end.
	/// </summary>
	private readonly string? cache = Normalize(cache);

	/// <summary>
	/// The folder of the responses, with a separator at the end.
	/// </summary>
	private readonly string? responses = Normalize(responses);

	/// <summary>
	/// The container of the app, with a separator at the end.
	/// </summary>
	private readonly string? home = Normalize(home);

	/// <summary>
	/// Gives the path to save: relative to a folder of the app when under it.
	/// </summary>
	/// <param name="path">The path, or <see langword="null"/>.</param>
	/// <returns>The path to save.</returns>
	public string? ToStored(string? path)
	{
		if (string.IsNullOrEmpty(path))
		{
			return path;
		}

		string full = Path.GetFullPath(path);
		if (this.responses != null && full.StartsWith(this.responses, StringComparison.Ordinal))
		{
			return ResponsesMark + "/" + full[this.responses.Length..];
		}

		if (this.appData != null && full.StartsWith(this.appData, StringComparison.Ordinal))
		{
			return AppDataMark + "/" + full[this.appData.Length..];
		}

		if (this.cache != null && full.StartsWith(this.cache, StringComparison.Ordinal))
		{
			return CacheMark + "/" + full[this.cache.Length..];
		}

		if (this.home != null)
		{
			// The system gives the temporary folder also through the link /private
			string inside = full.StartsWith("/private" + this.home, StringComparison.Ordinal) ? full["/private".Length..] : full;
			if (inside.StartsWith(this.home, StringComparison.Ordinal))
			{
				return HomeMark + "/" + inside[this.home.Length..];
			}
		}

		return full;
	}

	/// <summary>
	/// Gives the path of the device from a path saved.
	/// </summary>
	/// <param name="stored">The path saved, or <see langword="null"/>.</param>
	/// <returns>The path of the device.</returns>
	public string? FromStored(string? stored)
	{
		if (string.IsNullOrEmpty(stored))
		{
			return stored;
		}

		if (this.responses != null && stored.StartsWith(ResponsesMark + "/", StringComparison.Ordinal))
		{
			return Path.Combine(this.responses, stored[(ResponsesMark.Length + 1)..]);
		}

		if (this.responses != null && stored.StartsWith(OldResponses, StringComparison.Ordinal))
		{
			return Path.Combine(this.responses, stored[OldResponses.Length..]);
		}

		if (this.appData != null && stored.StartsWith(AppDataMark + "/", StringComparison.Ordinal))
		{
			return Path.Combine(this.appData, stored[(AppDataMark.Length + 1)..]);
		}

		if (this.cache != null && stored.StartsWith(CacheMark + "/", StringComparison.Ordinal))
		{
			return Path.Combine(this.cache, stored[(CacheMark.Length + 1)..]);
		}

		if (this.home != null && stored.StartsWith(HomeMark + "/", StringComparison.Ordinal))
		{
			return Path.Combine(this.home, stored[(HomeMark.Length + 1)..]);
		}

		return stored;
	}

	/// <summary>
	/// Gives a folder with a separator at the end.
	/// </summary>
	/// <param name="folder">The folder, or <see langword="null"/>.</param>
	/// <returns>The folder, or <see langword="null"/>.</returns>
	private static string? Normalize(string? folder)
		=> string.IsNullOrEmpty(folder) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
}
