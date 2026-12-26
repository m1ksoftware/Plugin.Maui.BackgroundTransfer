// --------------------------------------------------------------------------------------------------------------------
// File:        BodyStream.cs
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

namespace Plugin.Maui.BackgroundTransfer.Core;

/// <summary>
/// The body of a request over a file, read in blocks: a part of the file, with bytes before and after it (the ones of a
/// form). It can start again (redirects).
/// </summary>
/// <param name="head">The bytes before the file.</param>
/// <param name="file">The file (disposed with this).</param>
/// <param name="start">Where the part of the file starts.</param>
/// <param name="count">The bytes of the part of the file.</param>
/// <param name="tail">The bytes after the file.</param>
internal sealed class BodyStream(byte[] head, FileStream file, long start, long count, byte[] tail) : Stream
{
	/// <summary>
	/// The size of the blocks read.
	/// </summary>
	internal const int BufferSize = 81920;

	/// <summary>
	/// Where the next read starts.
	/// </summary>
	private long position;

	/// <summary>
	/// Gets a value indicating whether it reads: yes.
	/// </summary>
	public override bool CanRead => true;

	/// <summary>
	/// Gets a value indicating whether it seeks: yes.
	/// </summary>
	public override bool CanSeek => true;

	/// <summary>
	/// Gets a value indicating whether it writes: no.
	/// </summary>
	public override bool CanWrite => false;

	/// <summary>
	/// Gets the length.
	/// </summary>
	public override long Length => head.Length + count + tail.Length;

	/// <summary>
	/// Gets or sets where the next read starts.
	/// </summary>
	public override long Position
	{
		get => this.position;
		set => this.position = value;
	}

	/// <summary>
	/// Opens a file to read it in blocks.
	/// </summary>
	/// <param name="path">The file.</param>
	/// <returns>The file.</returns>
	public static FileStream OpenFile(string path)
		=> new(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

	/// <summary>
	/// Opens the body of a request that is not just its file: the form around it, or the part of it to send now.
	/// </summary>
	/// <param name="request">The request.</param>
	/// <param name="session">The resumable upload, or <see langword="null"/>.</param>
	/// <returns>The body and its type.</returns>
	public static (BodyStream Body, string ContentType) Open(TransferRequest request, ResumableSession? session)
	{
		FileStream file = OpenFile(request.BodyFilePath!);
		if (session != null)
		{
			return (new BodyStream([], file, session.Offset, session.Count, []), ResumableSession.PartContentType);
		}

		(byte[] head, byte[] tail, string contentType) = MultipartEncoder.Encode(request);
		return (new BodyStream(head, file, 0, file.Length, tail), contentType);
	}

	/// <summary>
	/// Writes the whole body on a file, through a temporary one (the system may still hold the one of an attempt stopped).
	/// </summary>
	/// <param name="path">The file.</param>
	/// <param name="cancellationToken">Stops writing.</param>
	/// <returns>A task that completes when written.</returns>
	public async Task WriteToAsync(string path, CancellationToken cancellationToken)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		string temporary = path + ".tmp";
		try
		{
			var target = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous);
			await using (target.ConfigureAwait(false))
			{
				await this.CopyToAsync(target, BufferSize, cancellationToken).ConfigureAwait(false);
			}

			File.Move(temporary, path, true);
		}
		catch
		{
			TransferStore.TryDelete(temporary);
			throw;
		}
	}

	/// <summary>
	/// Reads bytes.
	/// </summary>
	/// <param name="buffer">The buffer.</param>
	/// <param name="cancellationToken">Stops reading.</param>
	/// <returns>The bytes read; 0 at the end.</returns>
	/// <exception cref="IOException">The file is shorter than when it was opened.</exception>
	public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
	{
		int read = this.ReadBytes(buffer.Span);
		if (read >= 0)
		{
			return read;
		}

		return this.Moved(await file.ReadAsync(this.InFile(buffer), cancellationToken).ConfigureAwait(false));
	}

	/// <summary>
	/// Reads bytes.
	/// </summary>
	/// <param name="buffer">The buffer.</param>
	/// <param name="offset">Where in it.</param>
	/// <param name="size">How many at most.</param>
	/// <param name="cancellationToken">Stops reading.</param>
	/// <returns>The bytes read.</returns>
	public override Task<int> ReadAsync(byte[] buffer, int offset, int size, CancellationToken cancellationToken)
		=> this.ReadAsync(buffer.AsMemory(offset, size), cancellationToken).AsTask();

	/// <summary>
	/// Reads bytes.
	/// </summary>
	/// <param name="buffer">The buffer.</param>
	/// <param name="offset">Where in it.</param>
	/// <param name="size">How many at most.</param>
	/// <returns>The bytes read.</returns>
	public override int Read(byte[] buffer, int offset, int size)
	{
		Memory<byte> memory = buffer.AsMemory(offset, size);
		int read = this.ReadBytes(memory.Span);
		return read >= 0 ? read : this.Moved(file.Read(this.InFile(memory).Span));
	}

	/// <summary>
	/// Moves where the next read starts.
	/// </summary>
	/// <param name="offset">The offset.</param>
	/// <param name="origin">From where.</param>
	/// <returns>The position.</returns>
	public override long Seek(long offset, SeekOrigin origin) => this.position = origin switch
	{
		SeekOrigin.Begin => offset,
		SeekOrigin.Current => this.position + offset,
		_ => this.Length + offset,
	};

	/// <summary>
	/// Does nothing.
	/// </summary>
	public override void Flush()
	{
	}

	/// <summary>
	/// Sets the length: not supported.
	/// </summary>
	/// <param name="value">The length.</param>
	public override void SetLength(long value) => throw new NotSupportedException();

	/// <summary>
	/// Writes: not supported.
	/// </summary>
	/// <param name="buffer">The buffer.</param>
	/// <param name="offset">Where in it.</param>
	/// <param name="size">How many.</param>
	public override void Write(byte[] buffer, int offset, int size) => throw new NotSupportedException();

	/// <summary>
	/// Closes the file.
	/// </summary>
	/// <param name="disposing">Whether called by <see cref="Stream.Dispose()"/>.</param>
	protected override void Dispose(bool disposing)
	{
		if (disposing)
		{
			file.Dispose();
		}

		base.Dispose(disposing);
	}

	/// <summary>
	/// Reads the bytes before or after the file.
	/// </summary>
	/// <param name="buffer">The buffer.</param>
	/// <returns>The bytes read (0 at the end), or a negative value when the file comes now.</returns>
	private int ReadBytes(Span<byte> buffer)
	{
		if (buffer.Length == 0 || this.position >= this.Length)
		{
			return 0;
		}

		long inFile = this.position - head.Length;
		if (inFile >= 0 && inFile < count)
		{
			return -1;
		}

		ReadOnlySpan<byte> source = inFile < 0 ? head.AsSpan((int)this.position) : tail.AsSpan((int)(inFile - count));
		int read = Math.Min(source.Length, buffer.Length);
		source[..read].CopyTo(buffer);
		this.position += read;
		return read;
	}

	/// <summary>
	/// Puts the file where the next read starts.
	/// </summary>
	/// <param name="buffer">The buffer.</param>
	/// <returns>The part of the buffer to fill.</returns>
	private Memory<byte> InFile(Memory<byte> buffer)
	{
		long done = this.position - head.Length;
		if (file.Position != start + done)
		{
			file.Position = start + done;
		}

		return buffer[..(int)Math.Min(buffer.Length, count - done)];
	}

	/// <summary>
	/// Counts the bytes read from the file.
	/// </summary>
	/// <param name="read">The bytes.</param>
	/// <returns>The bytes.</returns>
	private int Moved(int read)
	{
		if (read == 0)
		{
			throw new IOException("The file of the body became shorter while it was sent.");
		}

		this.position += read;
		return read;
	}
}
