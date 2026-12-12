using System.Buffers;
using System.Security.Cryptography;
using SchaleImRunner.Model;

namespace SchaleImRunner.Storage;

internal enum ReportPublishStage
{
    BeforeWrite,
    AfterWrite,
    BeforeFlush,
    AfterFlush,
    BeforeReadback,
    AfterReadback,
    BeforeRename,
    AfterRename,
}

public static class ReportPublisher
{
    public const int MaximumBytes = int.MaxValue;

    public static void Publish(string path, ReadOnlySpan<byte> bytes) =>
        Publish(path, bytes, MaximumBytes, null);

    internal static void Publish(
        string path,
        ReadOnlySpan<byte> bytes,
        Action<ReportPublishStage>? fault
    ) => Publish(path, bytes, MaximumBytes, fault);

    internal static void Publish(
        string path,
        ReadOnlySpan<byte> bytes,
        int maximumBytes,
        Action<ReportPublishStage>? fault = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes.Length, nameof(bytes));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bytes.Length, maximumBytes, nameof(bytes));
        if (File.Exists(path))
        {
            Verify(path, bytes);
            return;
        }
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            using (
                var file = new FileStream(
                    temporary,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            {
                fault?.Invoke(ReportPublishStage.BeforeWrite);
                file.Write(bytes);
                fault?.Invoke(ReportPublishStage.AfterWrite);
                fault?.Invoke(ReportPublishStage.BeforeFlush);
                file.Flush(true);
                fault?.Invoke(ReportPublishStage.AfterFlush);
            }
            fault?.Invoke(ReportPublishStage.BeforeReadback);
            Verify(temporary, bytes);
            fault?.Invoke(ReportPublishStage.AfterReadback);
            fault?.Invoke(ReportPublishStage.BeforeRename);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temporary, path, false);
                    break;
                }
                catch (IOException) when (File.Exists(path))
                {
                    Verify(path, bytes);
                    break;
                }
                catch (IOException) when (attempt < 2) { }
            }
            fault?.Invoke(ReportPublishStage.AfterRename);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    internal static void Publish(
        string path,
        Action<Stream> write,
        long maximumBytes,
        Action<ReportPublishStage>? fault = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(write);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        if (File.Exists(path))
        {
            using var output = new PublicationStream(Stream.Null, maximumBytes);
            write(output);
            if (output.Length == 0)
                throw new InvalidDataException("Published data is empty.");
            Verify(path, output.Length, output.Checksum());
            return;
        }
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            long length;
            byte[] checksum;
            using (
                var file = new FileStream(
                    temporary,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            using (var output = new PublicationStream(file, maximumBytes))
            {
                fault?.Invoke(ReportPublishStage.BeforeWrite);
                write(output);
                length = output.Length;
                if (length == 0)
                    throw new InvalidDataException("Published data is empty.");
                checksum = output.Checksum();
                fault?.Invoke(ReportPublishStage.AfterWrite);
                fault?.Invoke(ReportPublishStage.BeforeFlush);
                file.Flush(true);
                fault?.Invoke(ReportPublishStage.AfterFlush);
            }
            fault?.Invoke(ReportPublishStage.BeforeReadback);
            Verify(temporary, length, checksum);
            fault?.Invoke(ReportPublishStage.AfterReadback);
            fault?.Invoke(ReportPublishStage.BeforeRename);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temporary, path, false);
                    break;
                }
                catch (IOException) when (File.Exists(path))
                {
                    Verify(path, length, checksum);
                    break;
                }
                catch (IOException) when (attempt < 2) { }
            }
            fault?.Invoke(ReportPublishStage.AfterRename);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static void Verify(string path, long length, byte[] checksum)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (
            file.Length != length
            || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), checksum)
        )
            throw new InvalidDataException("Published report differs from the requested bytes.");
    }

    private sealed class PublicationStream(Stream destination, long maximumBytes) : Stream
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(
            HashAlgorithmName.SHA256
        );
        private long length;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => length;
        public override long Position
        {
            get => length;
            set => throw new NotSupportedException();
        }

        public byte[] Checksum() => hash.GetHashAndReset();

        public override void Flush() => destination.Flush();

        public override void Write(byte[] buffer, int offset, int count) =>
            Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > maximumBytes - length)
                throw new InvalidDataException("Published data exceeds the size limit.");
            destination.Write(buffer);
            hash.AppendData(buffer);
            length += buffer.Length;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                hash.Dispose();
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static void Verify(string path, ReadOnlySpan<byte> bytes)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length != bytes.Length)
            throw new InvalidDataException("Published report differs from the requested bytes.");
        int size = Math.Min(4096, bytes.Length);
        byte[]? rented = null;
        Span<byte> buffer =
            size <= Cells.StackallocThreshold
                ? stackalloc byte[size]
                : (rented = ArrayPool<byte>.Shared.Rent(size)).AsSpan(0, size);
        try
        {
            int offset = 0;
            while (offset < bytes.Length)
            {
                int length = Math.Min(buffer.Length, bytes.Length - offset);
                file.ReadExactly(buffer[..length]);
                if (!buffer[..length].SequenceEqual(bytes.Slice(offset, length)))
                    throw new InvalidDataException(
                        "Published report differs from the requested bytes."
                    );
                offset += length;
            }
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
