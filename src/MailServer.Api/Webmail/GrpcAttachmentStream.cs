using Google.Protobuf;
using Grpc.Core;
using MailServer.Webmail.V1;

namespace MailServer.Api;

internal sealed class GrpcAttachmentStream(IServerStreamWriter<AttachmentChunk> writer) : Stream
{
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _length;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (!buffer.IsEmpty)
        {
            var count = Math.Min(_buffer.Length - _length, buffer.Length);
            buffer[..count].CopyTo(_buffer.AsMemory(_length));
            _length += count;
            buffer = buffer[count..];
            if (_length == _buffer.Length) await FlushAsync(cancellationToken);
        }
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (_length == 0) return;
        await writer.WriteAsync(new AttachmentChunk { Data = ByteString.CopyFrom(_buffer, 0, _length) }, cancellationToken);
        _length = 0;
    }

    public override void Flush() => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
