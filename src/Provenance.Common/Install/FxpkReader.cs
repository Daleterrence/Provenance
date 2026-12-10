using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Provenance.Common.Win32;

namespace Provenance.Common.Install;

internal sealed class FxpkReader : Stream
{
    private const uint Lzms = 5;
    private const int MostBlock = 64 * 1024 * 1024;
    private readonly Stream _src;
    private readonly int _maxBlock;
    private readonly byte[] _block;
    private byte[] _packed = [];
    private int _pos, _len;
    private IntPtr _decompressor;

    public FxpkReader(Stream src)
    {
        _src = src;
        var head = new byte[16];
        if (!ReadFull(head)) throw SeDownload.Refused("the FXPK header is cut off");
        if (!head.AsSpan(0, 4).SequenceEqual("FXPK"u8)) throw SeDownload.Refused("the stream doesn't start with FXPK");
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
        if (version != 1) throw SeDownload.Refused($"FXPK version {version}");
        uint max = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8));
        if (max is 0 or > MostBlock) throw SeDownload.Refused($"an FXPK block size of {max}");
        _maxBlock = (int)max;
        _block = new byte[_maxBlock];
        if (!Cabinet.CreateDecompressor(Lzms, IntPtr.Zero, out _decompressor))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Windows couldn't start its LZMS decompressor");
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0 || (_pos == _len && !NextBlock())) return 0;
        int n = Math.Min(buffer.Length, _len - _pos);
        _block.AsSpan(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }

    private bool NextBlock()
    {
        var head = new byte[8];
        int got = ReadSome(head);
        if (got == 0) return false;
        if (got < head.Length) throw SeDownload.Refused("an FXPK block header is cut off");
        uint packed = BinaryPrimitives.ReadUInt32LittleEndian(head), raw = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
        if (raw == 0 || raw > _maxBlock || packed == 0 || packed > 2L * _maxBlock + 4096)
            throw SeDownload.Refused($"an FXPK block of {packed} bytes holding {raw}, with a {_maxBlock} byte block size");
        if (_packed.Length < packed) _packed = new byte[packed];
        if (!ReadFull(_packed.AsSpan(0, (int)packed))) throw SeDownload.Refused("an FXPK block is cut off");
        if (!Cabinet.Decompress(_decompressor, _packed, (nint)packed, _block, (nint)raw, out var size) || size != raw)
            throw SeDownload.Refused($"an FXPK block didn't unpack to the {raw} bytes it said");
        (_pos, _len) = (0, (int)raw);
        return true;
    }

    private int ReadSome(Span<byte> buf)
    {
        int got = 0, n;
        while (got < buf.Length && (n = _src.Read(buf[got..])) > 0) got += n;
        return got;
    }

    private bool ReadFull(Span<byte> buf) => ReadSome(buf) == buf.Length;

    protected override void Dispose(bool disposing)
    {
        if (_decompressor != IntPtr.Zero)
        {
            Cabinet.CloseDecompressor(_decompressor);
            _decompressor = IntPtr.Zero;
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
