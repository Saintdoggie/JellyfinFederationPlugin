using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services;

public partial class FederationItemCache
{
    // One atomic replacement, always relative to the plain JSON snapshot.
    // No chain of patches, separate index transaction or unbounded history.
    private static ReadOnlySpan<byte> DeltaMagic => "JFCD1"u8;
    private const int MinimumDeltaBase = 8 * 1024 * 1024;
    private const int DeltaLimit = 4 * 1024 * 1024;
    private bool _hasDelta;
    private bool _closing;
    private bool _invalidDelta;

    private byte[]? TrySaveDelta(CachePayload payload, EntrySpan[]? spans = null, string[]? edits = null)
    {
        if (_closing || _recoveryPending || _hasProgress || _baseFingerprint == null
            || !File.Exists(_cacheFilePath)) return null;

        try
        {
            using var original = File.OpenRead(_cacheFilePath);
            if (original.Length < MinimumDeltaBase) return null;
            using var patch = new MemoryStream();
            using var writer = new DeltaWriter(original, patch, (int)Math.Min(DeltaLimit, original.Length / 8));
            var digest = spans == null ? SerializeSnapshot(payload, writer) : WriteEntries(payload, writer, spans, edits);
            writer.Complete(_baseFingerprint);
            string? temp = null;
            try
            {
                using (var output = CreateCacheTemp(ProgressPath, FileAccess.Write, 4096, out temp))
                {
                    output.Write(DeltaMagic);
                    output.Write(_baseFingerprint);
                    output.Write(digest);
                    patch.WriteTo(output);
                    output.Flush(flushToDisk: true);
                }
                File.Move(temp, ProgressPath, overwrite: true);
            }
            catch
            {
                try { if (temp != null) File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
            return digest;
        }
        catch (DeltaTooLargeException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogWarning(ex, "[Federation] Could not save incremental changes. Writing a full catalog");
            return null;
        }
    }

    // A clean stop leaves a self-contained cache for backups and older plugins.
    // Use the committed bytes, never a partially applied in-memory sync.
    internal void ConsolidateForShutdown()
    {
        lock (_saveGate)
        {
            _closing = true;
            ConsolidateDelta();
        }
    }

    // Before a temporary checkpoint reuses the sidecar slot, preserve the
    // last committed state in the base JSON even if the next checkpoint tears.
    // Called with _saveGate held.
    private bool ConsolidateDelta()
    {
        if (!_hasDelta) return true;
        if (_savedFingerprint == null || _baseFingerprint == null) return false;
        string? temp = null;
        try
        {
            using (var original = File.OpenRead(_cacheFilePath))
            using (var changes = File.OpenRead(ProgressPath))
            using (var output = CreateCacheTemp(_cacheFilePath, FileAccess.Write, 131072, out temp))
            {
                Span<byte> header = stackalloc byte[5 + 2 * SHA256.HashSizeInBytes];
                changes.ReadExactly(header);
                if (!header[..5].SequenceEqual(DeltaMagic)
                    || !header[5..37].SequenceEqual(_baseFingerprint)
                    || !header[37..].SequenceEqual(_savedFingerprint)
                    || !SHA256.HashData(original).AsSpan().SequenceEqual(_baseFingerprint))
                    throw new InvalidDataException("Catalog changed during consolidation");
                using var reader = new DeltaReader(original, changes);
                using var sha = SHA256.Create();
                using var checkedReader = new CryptoStream(reader, sha, CryptoStreamMode.Read);
                checkedReader.CopyTo(output);
                if (!_savedFingerprint.AsSpan().SequenceEqual(sha.Hash))
                    throw new InvalidDataException("Incomplete catalog changes");
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, _cacheFilePath, overwrite: true);
            temp = null;
            _baseFingerprint = _savedFingerprint;
            _hasDelta = false;
            File.Delete(ProgressPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            try { if (temp != null) File.Delete(temp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            _logger.LogWarning(ex, "[Federation] Could not consolidate the catalog. Keep its progress file alongside it");
            return false;
        }
    }

    private sealed class DeltaTooLargeException : IOException { }

    // Positive length: literal bytes. Negative length: copy from the following
    // absolute Int64 base offset. Copy spans are ordered and never overlap.
    // Buffer a small lookahead so variable-size inserts do not dirty every
    // subsequent block. For widespread changes abandon the patch early.
    private sealed class DeltaWriter(Stream original, MemoryStream patch, int limit) : Stream
    {
        private const int Block = 16 * 1024;
        private readonly byte[] _block = new byte[Block];
        private readonly byte[] _window = new byte[Block * 8];
        private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private int _start, _end, _used, _run;
        private long _offset;
        private bool _eof;

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                var count = Math.Min(Block - _used, bytes.Length);
                bytes[..count].CopyTo(_block.AsSpan(_used));
                bytes = bytes[count..];
                _used += count;
                if (_used == Block) Emit();
            }
        }

        private void Fill()
        {
            if (_eof) return;
            _window.AsSpan(_start, _end - _start).CopyTo(_window);
            _end -= _start;
            _start = 0;
            while (_end < _window.Length)
            {
                int n = original.Read(_window.AsSpan(_end));
                if (n == 0) { _eof = true; break; }
                _sha.AppendData(_window, _end, n);
                _end += n;
            }
        }

        // Advance through the same window Complete hashes. Flush literals
        // without searching ahead: a coincidental match could otherwise
        // consume the first bytes of the next indexed record.
        internal void CopyOriginal(Stream destination, long start, long length)
        {
            if (start < _offset || length <= 0 || start > original.Length - length)
                throw new InvalidDataException("Invalid catalog span");
            if (_used != 0)
            {
                FlushRun();
                Literal(_block.AsSpan(0, _used));
                _used = 0;
            }
            if (_offset != start) FlushRun();
            while (_offset < start || length > 0)
            {
                if (_start == _end) Fill();
                if (_start == _end) throw new EndOfStreamException();
                if (_offset < start)
                {
                    int skip = (int)Math.Min(start - _offset, _end - _start);
                    _start += skip;
                    _offset += skip;
                    continue;
                }

                // The digest stream writes straight back to this writer.
                // Each block is already in the comparison window, so Emit
                // folds it into the current copy command with no search.
                int n = (int)Math.Min(length, _end - _start);
                var before = _offset;
                destination.Write(_window.AsSpan(_start, n));
                if (_used != 0) Emit();
                if (_offset - before != n) throw new InvalidDataException("Catalog span did not match");
                length -= n;
            }
        }

        private void Literal(ReadOnlySpan<byte> bytes)
        {
            if (patch.Length + 4 + bytes.Length > limit) throw new DeltaTooLargeException();
            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
            patch.Write(size);
            patch.Write(bytes);
        }

        private void Emit()
        {
            var bytes = _block.AsSpan(0, _used);
            if (_end - _start < _used) Fill();
            int skip = 0;
            if (!_window.AsSpan(_start, _end - _start).StartsWith(bytes))
            {
                Fill();
                skip = _window.AsSpan(_start, _end - _start).IndexOf(bytes);
            }
            if (skip != 0 || _run > int.MaxValue - _used) FlushRun();
            if (skip < 0)
            {
                Literal(bytes);
            }
            else
            {
                _offset += skip + _used;
                _start += skip + _used;
                _run += _used;
            }
            _used = 0;
            if (patch.Length > limit) throw new DeltaTooLargeException();
        }

        private void FlushRun()
        {
            if (_run == 0) return;
            Span<byte> command = stackalloc byte[12];
            BinaryPrimitives.WriteInt32LittleEndian(command, -_run);
            BinaryPrimitives.WriteInt64LittleEndian(command[4..], _offset - _run);
            patch.Write(command);
            _run = 0;
        }

        internal void Complete(byte[] expected)
        {
            if (_used != 0) Emit();
            FlushRun();
            if (patch.Length > limit) throw new DeltaTooLargeException();
            while (!_eof) { _start = _end; Fill(); }
            if (!_sha.GetHashAndReset().AsSpan().SequenceEqual(expected))
                throw new InvalidDataException("Base catalog was replaced");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _sha.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanWrite => true;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class DeltaReader : Stream
    {
        private readonly Stream _original, _patch;
        private Stream _current;
        private int _remaining;

        internal DeltaReader(Stream original, Stream patch)
        {
            if (patch.Length - patch.Position > DeltaLimit) throw new InvalidDataException();
            original.Position = 0;
            _original = original;
            _current = _patch = patch;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            if (_remaining == 0)
            {
                if (_patch.Position == _patch.Length) return 0;
                Span<byte> bytes = stackalloc byte[8];
                _patch.ReadExactly(bytes[..4]);
                int length = BinaryPrimitives.ReadInt32LittleEndian(bytes);
                if (length == 0 || length == int.MinValue) throw new InvalidDataException();
                _remaining = Math.Abs(length);
                _current = length > 0 ? _patch : _original;
                if (length < 0)
                {
                    _patch.ReadExactly(bytes);
                    long start = BinaryPrimitives.ReadInt64LittleEndian(bytes);
                    if (start < _original.Position || start > _original.Length) throw new InvalidDataException();
                    _original.Position = start;
                }
                if (_remaining > _current.Length - _current.Position) throw new InvalidDataException();
            }
            var n = _current.Read(buffer[..Math.Min(buffer.Length, _remaining)]);
            if (n == 0) throw new EndOfStreamException();
            _remaining -= n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
