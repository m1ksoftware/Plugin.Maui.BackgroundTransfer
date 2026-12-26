// --------------------------------------------------------------------------------------------------------------------
// File:        MultipartForm.cs
// Project:     Plugin.Maui.BackgroundTransfer
// Created:     2026-12-26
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

namespace Plugin.Maui.BackgroundTransfer;

/// <summary>
/// Sends the file of an upload as a part of a form (<c>multipart/form-data</c>), as a web page does
/// (<see cref="TransferRequest.Multipart"/>).
/// </summary>
/// <remarks>
/// The fields come before the file, in their order. The type of the part of the file is
/// <see cref="TransferRequest.ContentType"/> (<c>application/octet-stream</c> when not set). The body is built while it is
/// sent; iOS and Mac Catalyst want it on a file: a copy with the form is written before each attempt, so the device needs its space.
/// </remarks>
public sealed record MultipartForm
{
	/// <summary>
	/// Gets or sets the name of the field of the file (default <c>file</c>).
	/// </summary>
	public string FileFieldName { get; init; } = "file";

	/// <summary>
	/// Gets or sets the name of the file told to the server; <see langword="null"/> (default) for the one of
	/// <see cref="TransferRequest.BodyFilePath"/>.
	/// </summary>
	public string? FileName { get; init; }

	/// <summary>
	/// Gets or sets the other fields of the form (text).
	/// </summary>
	public IReadOnlyDictionary<string, string> Fields { get; init; } = new Dictionary<string, string>();

	/// <summary>
	/// Checks the form.
	/// </summary>
	/// <exception cref="ArgumentException">A value is not valid.</exception>
	internal void Validate()
	{
		if (string.IsNullOrEmpty(this.FileFieldName) || this.Fields.Keys.Any(string.IsNullOrEmpty))
		{
			throw new ArgumentException("The fields of a form need a name.", nameof(TransferRequest.Multipart));
		}
	}
}
