// --------------------------------------------------------------------------------------------------------------------
// File:        TransferKind.cs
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

namespace Plugin.Maui.BackgroundTransfer;

/// <summary>
/// What a transfer moves.
/// </summary>
public enum TransferKind
{
	/// <summary>
	/// A file sent as the body of the request (any method, default <c>POST</c>); the response is kept on a file.
	/// </summary>
	Upload,

	/// <summary>
	/// The response saved on a file (any method, default <c>GET</c>, with an optional small body, e.g. a SOAP request).
	/// </summary>
	Download,
}
