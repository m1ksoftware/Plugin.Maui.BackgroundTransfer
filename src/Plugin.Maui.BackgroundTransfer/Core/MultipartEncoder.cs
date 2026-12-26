// --------------------------------------------------------------------------------------------------------------------
// File:        MultipartEncoder.cs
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

using System.Text;

namespace Plugin.Maui.BackgroundTransfer.Core;

/// <summary>
/// Writes what goes around the file of a form (<c>multipart/form-data</c>, RFC 7578), as the browsers do.
/// </summary>
internal static class MultipartEncoder
{
	/// <summary>
	/// Gives the bytes before and after the file.
	/// </summary>
	/// <param name="request">The request.</param>
	/// <returns>The bytes before the file, those after it, and the type of the body.</returns>
	public static (byte[] Head, byte[] Tail, string ContentType) Encode(TransferRequest request)
	{
		MultipartForm form = request.Multipart!;

		// Random: a file cannot be made to end its part early
		string boundary = $"----transfer-{Guid.NewGuid():N}";
		var head = new StringBuilder();
		foreach ((string name, string value) in form.Fields)
		{
			head.Append("--").Append(boundary).Append("\r\nContent-Disposition: form-data; name=\"").Append(Escape(name)).Append("\"\r\n\r\n")
				.Append(value).Append("\r\n");
		}

		string fileName = form.FileName ?? Path.GetFileName(request.BodyFilePath!);
		string type = string.IsNullOrEmpty(request.ContentType) ? "application/octet-stream" : request.ContentType;
		head.Append("--").Append(boundary).Append("\r\nContent-Disposition: form-data; name=\"").Append(Escape(form.FileFieldName))
			.Append("\"; filename=\"").Append(Escape(fileName)).Append("\"\r\nContent-Type: ").Append(type).Append("\r\n\r\n");
		return (Encoding.UTF8.GetBytes(head.ToString()), Encoding.UTF8.GetBytes($"\r\n--{boundary}--\r\n"), $"multipart/form-data; boundary={boundary}");
	}

	/// <summary>
	/// Escapes a name in quotes: a name cannot add headers or fields.
	/// </summary>
	/// <param name="name">The name.</param>
	/// <returns>The name escaped.</returns>
	private static string Escape(string name) => name.Replace("\"", "%22", StringComparison.Ordinal).Replace("\r", "%0D", StringComparison.Ordinal).Replace("\n", "%0A", StringComparison.Ordinal);
}
