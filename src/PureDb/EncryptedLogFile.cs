using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PureDb;

/// <summary>原生追加日志的认证加密视图。各次写入独立封装，随机读只解密所覆盖的块。</summary>
internal sealed class EncryptedLogFile : FileStream
{
    private const int FileHeader = 64, Prefix = 32, Tag = 16, RecordHeader = Prefix + Tag, Chunk = 65536;
    private const int MaxRecord = 256 * 1024 * 1024 + 16;
    private readonly byte[] _fileKey = [];
    private readonly List<Extent> _records = [];
    private long _logicalLength, _position, _physicalEnd = FileHeader;
    /// <summary>记录逻辑区间、实际物理位置和每次写入随机产生的子密钥标识。</summary>
    /// <param name="Start">逻辑起始位置。</param>
    /// <param name="Physical">物理记录头位置。</param>
    /// <param name="Size">明文长度。</param>
    /// <param name="Id">来自系统密码学随机源的标识。</param>
    private readonly record struct Extent(long Start, long Physical, int Size, Guid Id)
    {
        /// <summary>完整记录之后的物理偏移，包含每块认证标签。</summary>
        internal long End => checked(Physical + RecordHeader + Size + ((Size + (long)Chunk - 1) / Chunk) * Tag);
    }

    /// <summary>认证文件头并索引已经完整写入的记录，凭据错误时不修改已有文件。</summary>
    /// <param name="path">原生密文文件路径。</param>
    /// <param name="mode">现有工作库或私有压缩输出的创建方式。</param>
    /// <param name="credentials">密钥或口令。</param>
    internal EncryptedLogFile(string path, FileMode mode, DatabaseEncryption credentials)
        : base(path, mode, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess)
    {
        try
        {
            long size = RandomAccess.GetLength(SafeFileHandle);
            Span<byte> header = stackalloc byte[FileHeader];
            if (size == 0)
            {
                "PUREENC1"u8.CopyTo(header);
                BinaryPrimitives.WriteInt32LittleEndian(header[8..], credentials.Kind);
                BinaryPrimitives.WriteInt32LittleEndian(header[12..], credentials.Kind == 2 ? DatabaseEncryption.Iterations : 0);
                RandomNumberGenerator.Fill(header[16..32]);
                _fileKey = credentials.Derive(header[16..32]);
                HMACSHA256.HashData(_fileKey, header[..32], header[32..]);
                RandomAccess.Write(SafeFileHandle, header, 0);
            }
            else
            {
                PhysicalRead(header, 0);
                if (!header[..8].SequenceEqual("PUREENC1"u8))
                    throw new InvalidDataException("Expected an encrypted PureDb database.");
                if (BinaryPrimitives.ReadInt32LittleEndian(header[8..]) != credentials.Kind ||
                    BinaryPrimitives.ReadInt32LittleEndian(header[12..]) != (credentials.Kind == 2 ? DatabaseEncryption.Iterations : 0))
                    throw new CryptographicException("Encrypted database credential type or header is invalid.");
                _fileKey = credentials.Derive(header[16..32]);
                Span<byte> mac = stackalloc byte[32];
                HMACSHA256.HashData(_fileKey, header[..32], mac);
                if (!CryptographicOperations.FixedTimeEquals(mac, header[32..]))
                    throw new CryptographicException("Encrypted database key or header is invalid.");
                Refresh();
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>已完整封装的逻辑字节数。</summary>
    public override long Length => _logicalLength;
    /// <summary>原生写入器在逻辑日志中的游标。</summary>
    public override long Position
    {
        get => _position;
        set => _position = value >= 0 && value <= Length ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    /// <summary>按逻辑位置、大小和随机标识还原经认证的记录前缀。</summary>
    /// <param name="record">当前写入的区间。</param>
    /// <param name="prefix">接收固定前缀的缓冲区。</param>
    private static void EncodePrefix(Extent record, Span<byte> prefix)
    {
        BinaryPrimitives.WriteInt32LittleEndian(prefix, record.Size);
        BinaryPrimitives.WriteInt32LittleEndian(prefix[4..], ~record.Size);
        BinaryPrimitives.WriteInt64LittleEndian(prefix[8..], record.Start);
        record.Id.TryWriteBytes(prefix[16..32]);
    }

    /// <summary>每条记录使用独立的 AES-GCM 子密钥，备份分叉和恢复后再次写入也产生新的子密钥。</summary>
    /// <param name="prefix">包含 128 位随机标识的完整前缀。</param>
    /// <returns>由调用方释放的认证加密器。</returns>
    private AesGcm Cipher(ReadOnlySpan<byte> prefix)
    {
        Span<byte> key = stackalloc byte[32];
        HKDF.Expand(HashAlgorithmName.SHA256, _fileKey, key, prefix);
        try
        {
            return new AesGcm(key, Tag);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>在持有数据库写入保护时索引其他进程追加的完整记录，认证通过前不信任其长度。</summary>
    internal void Refresh()
    {
        long length = RandomAccess.GetLength(SafeFileHandle);
        if (length < _physicalEnd)
            throw new InvalidDataException("Encrypted database prefix was truncated.");
        Span<byte> header = stackalloc byte[RecordHeader];
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        while (length - _physicalEnd >= RecordHeader)
        {
            PhysicalRead(header, _physicalEnd);
            using var cipher = Cipher(header[..Prefix]);
            cipher.Decrypt(nonce, [], header[Prefix..], [], header[..Prefix]);
            int size = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (size <= 0 || size > MaxRecord || BinaryPrimitives.ReadInt32LittleEndian(header[4..]) != ~size ||
                BinaryPrimitives.ReadInt64LittleEndian(header[8..]) != _logicalLength)
                throw new InvalidDataException("Invalid authenticated record boundary.");
            var record = new Extent(_logicalLength, _physicalEnd, size, new Guid(header[16..32]));
            if (record.End > length)
                break;
            _records.Add(record);
            _logicalLength = checked(_logicalLength + size);
            _physicalEnd = record.End;
        }
    }

    /// <summary>已提交逻辑前缀验证成功后，才截去中断写入留下的物理尾部。</summary>
    internal void FinishRecovery()
    {
        if (RandomAccess.GetLength(SafeFileHandle) != _physicalEnd)
        {
            RandomAccess.SetLength(SafeFileHandle, _physicalEnd);
            RandomAccess.FlushToDisk(SafeFileHandle);
        }
    }

    /// <summary>完整性检查时重新认证磁盘文件头和快照内的记录头，覆盖打开后发生的损坏。</summary>
    /// <param name="logicalEnd">受当前读取保护的已提交边界。</param>
    /// <param name="token">允许在记录头之间取消。</param>
    internal void VerifyHeaders(long logicalEnd, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[FileHeader];
        Span<byte> expected = stackalloc byte[Prefix];
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        PhysicalRead(header, 0);
        HMACSHA256.HashData(_fileKey, header[..Prefix], expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, header[Prefix..]))
            throw new CryptographicException("Encrypted file header authentication failed.");
        foreach (var record in _records)
        {
            if (record.Start >= logicalEnd)
                break;
            token.ThrowIfCancellationRequested();
            PhysicalRead(header[..RecordHeader], record.Physical);
            EncodePrefix(record, expected);
            if (!header[..Prefix].SequenceEqual(expected))
                throw new InvalidDataException("Encrypted record header changed.");
            using var cipher = Cipher(expected);
            cipher.Decrypt(nonce, [], header[Prefix..RecordHeader], [], expected);
        }
        ReadLogical(header[..16], 0);
    }

    /// <summary>写入一个新封装，记录头和每一块数据分别认证。</summary>
    /// <param name="buffer">原生文件头或完整的事务帧。</param>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty)
            return;
        if (Position != Length || buffer.Length > MaxRecord)
            throw new InvalidOperationException("Encrypted logs require a bounded append.");
        Span<byte> header = stackalloc byte[RecordHeader];
        RandomNumberGenerator.Fill(header[16..32]);
        var record = new Extent(Length, _physicalEnd, buffer.Length, new Guid(header[16..32]));
        EncodePrefix(record, header);
        using var cipher = Cipher(header[..Prefix]);
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        cipher.Encrypt(nonce, [], [], header[Prefix..], header[..Prefix]);
        int capacity = Math.Min(Chunk, buffer.Length);
        byte[] packed = ArrayPool<byte>.Shared.Rent(RecordHeader + capacity + Tag);
        try
        {
            header.CopyTo(packed);
            long physical = _physicalEnd;
            for (int block = 1; !buffer.IsEmpty; block++)
            {
                int size = Math.Min(buffer.Length, Chunk);
                int start = block == 1 ? RecordHeader : 0;
                BinaryPrimitives.WriteInt32LittleEndian(nonce[8..], block);
                cipher.Encrypt(nonce, buffer[..size], packed.AsSpan(start, size), packed.AsSpan(start + size, Tag), header[..Prefix]);
                RandomAccess.Write(SafeFileHandle, packed.AsSpan(0, start + size + Tag), physical);
                physical += start + size + Tag;
                buffer = buffer[size..];
            }
        }
        finally { ArrayPool<byte>.Shared.Return(packed); }
        _records.Add(record);
        _position = _logicalLength = checked(_logicalLength + record.Size);
        _physicalEnd = record.End;
    }

    /// <summary>将数组中的一段数据作为一条加密记录追加。</summary>
    /// <param name="buffer">输入数组。</param>
    /// <param name="offset">数组起始位置。</param>
    /// <param name="count">待写字节数。</param>
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    /// <summary>写入已提交给系统，要求持久确认时显式同步物理密文。</summary>
    /// <param name="flushToDisk">是否要求将密文同步到存储设备。</param>
    public override void Flush(bool flushToDisk)
    {
        if (flushToDisk)
            RandomAccess.FlushToDisk(SafeFileHandle);
    }

    /// <summary>二分定位覆盖逻辑偏移的完整记录。</summary>
    /// <param name="offset">小于逻辑文件长度的偏移。</param>
    /// <returns>对应的记录序号。</returns>
    private int Locate(long offset)
    {
        int low = 0, high = _records.Count;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (_records[mid].Start <= offset)
                low = mid + 1;
            else
                high = mid;
        }
        return low - 1;
    }

    /// <summary>定位读取并验证每个涉及的密文块，验证失败时拒绝交付对应明文。</summary>
    /// <param name="destination">接收已认证明文的缓冲区。</param>
    /// <param name="offset">逻辑读取偏移。</param>
    internal void ReadLogical(Span<byte> destination, long offset)
    {
        if (offset < 0 || offset > Length - destination.Length)
            throw new EndOfStreamException();
        if (destination.IsEmpty)
            return;
        Span<byte> prefix = stackalloc byte[Prefix];
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        byte[]? packed = null, plain = null;
        try
        {
            for (int i = Locate(offset); !destination.IsEmpty; i++)
            {
                var record = _records[i];
                EncodePrefix(record, prefix);
                using var cipher = Cipher(prefix);
                int at = (int)(offset - record.Start);
                packed ??= ArrayPool<byte>.Shared.Rent(Chunk + Tag);
                while (at < record.Size && !destination.IsEmpty)
                {
                    int block = at / Chunk, within = at % Chunk;
                    int size = Math.Min(Chunk, record.Size - block * Chunk);
                    int take = Math.Min(size - within, destination.Length);
                    PhysicalRead(packed.AsSpan(0, size + Tag), record.Physical + RecordHeader + (long)block * (Chunk + Tag));
                    BinaryPrimitives.WriteInt32LittleEndian(nonce[8..], block + 1);
                    if (take == size)
                        cipher.Decrypt(nonce, packed.AsSpan(0, size), packed.AsSpan(size, Tag), destination[..size], prefix);
                    else
                    {
                        plain ??= ArrayPool<byte>.Shared.Rent(Chunk);
                        cipher.Decrypt(nonce, packed.AsSpan(0, size), packed.AsSpan(size, Tag), plain.AsSpan(0, size), prefix);
                        plain.AsSpan(within, take).CopyTo(destination);
                    }
                    at += take;
                    offset += take;
                    destination = destination[take..];
                }
            }
        }
        finally
        {
            if (plain is not null)
                ArrayPool<byte>.Shared.Return(plain, clearArray: true);
            if (packed is not null)
                ArrayPool<byte>.Shared.Return(packed);
        }
    }

    /// <summary>从物理密文文件中按绝对偏移读满缓冲区。</summary>
    /// <param name="bytes">接收完整数据的缓冲区。</param>
    /// <param name="offset">物理文件偏移。</param>
    private void PhysicalRead(Span<byte> bytes, long offset)
    {
        while (!bytes.IsEmpty)
        {
            int n = RandomAccess.Read(SafeFileHandle, bytes, offset);
            if (n == 0)
                throw new EndOfStreamException("Incomplete encrypted database.");
            bytes = bytes[n..];
            offset += n;
        }
    }

    /// <summary>将已提交逻辑边界转换为可单独备份的物理前缀长度。</summary>
    /// <param name="logical">已确认提交的逻辑结束偏移。</param>
    /// <returns>包含文件头和完整认证记录的字节数。</returns>
    internal long PhysicalPrefix(long logical)
    {
        if (logical == Length)
            return _physicalEnd;
        if (logical == 0)
            return FileHeader;
        if (logical < 0 || logical > Length)
            throw new ArgumentOutOfRangeException(nameof(logical));
        var record = _records[Locate(logical - 1)];
        if (record.Start + record.Size != logical)
            throw new InvalidDataException("Incomplete logical frame inside an authenticated record.");
        return record.End;
    }

    /// <summary>恢复时只允许截去完整的加密记录。</summary>
    /// <param name="value">新逻辑文件长度。</param>
    public override void SetLength(long value)
    {
        long physical = PhysicalPrefix(value);
        int keep = value == 0 ? 0 : Locate(value - 1) + 1;
        RandomAccess.SetLength(SafeFileHandle, physical);
        _records.RemoveRange(keep, _records.Count - keep);
        _logicalLength = value;
        _position = Math.Min(_position, value);
        _physicalEnd = physical;
    }

    /// <summary>释放底层句柄并清除当前文件的派生密钥。</summary>
    /// <param name="disposing">是否正在显式释放资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
            CryptographicOperations.ZeroMemory(_fileKey);
        base.Dispose(disposing);
    }
}
