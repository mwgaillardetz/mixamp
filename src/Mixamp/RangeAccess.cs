using Windows.Foundation;
using Windows.Storage.Streams;

namespace Mixamp;

// The stock managed stream adapter omits CloneStream and GetInputStreamAt.
// Each decoder reader needs its own cursor, including over shared cached bytes.
sealed class RangeAccess : IRandomAccessStream
{
    readonly Func<Stream> open;
    readonly Stream cursor;
    readonly IInputStream input;

    public RangeAccess(Plex server, string key, long length)
        : this(() => new RangeStream(server, key, length)) { }

    public RangeAccess(byte[] bytes) : this(() => new MemoryStream(bytes, writable: false)) { }

    RangeAccess(Func<Stream> open)
    {
        this.open = open;
        cursor = open();
        input = cursor.AsInputStream();
    }

    public bool CanRead => true;
    public bool CanWrite => false;
    public ulong Position => (ulong)cursor.Position;
    public ulong Size
    {
        get => (ulong)cursor.Length;
        set => throw new NotSupportedException();
    }

    public void Seek(ulong position) => cursor.Position = checked((long)position);

    public IRandomAccessStream CloneStream() => new RangeAccess(open);

    public IInputStream GetInputStreamAt(ulong position)
    {
        var stream = open();
        stream.Position = checked((long)position);
        return stream.AsInputStream();
    }

    public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(
        IBuffer buffer,
        uint count,
        InputStreamOptions options
    ) => input.ReadAsync(buffer, count, options);

    public IOutputStream GetOutputStreamAt(ulong position) => throw new NotSupportedException();

    public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer) =>
        throw new NotSupportedException();

    public IAsyncOperation<bool> FlushAsync() => throw new NotSupportedException();

    public void Dispose() => input.Dispose();
}
