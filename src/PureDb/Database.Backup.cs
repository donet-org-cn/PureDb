using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PureDb;

/// <remarks>本部分提供已提交原生日志的一致备份，备份文件可独立恢复且不需要复制旁路索引。</remarks>
public sealed partial class Database
{
    /// <summary>同步备份当前已提交快照；成功时以新文件发布，拒绝覆盖已有目标。</summary>
    /// <param name="destination">尚不存在的目标文件路径；父目录必须已存在。</param>
    /// <param name="cancellationToken">逐块检查的取消信号；取消或失败不发布半份备份。</param>
    /// <exception cref="IOException">目标已存在，或源读取、目标写入及刷盘失败。</exception>
    /// <exception cref="OperationCanceledException">备份发布前收到取消。</exception>
    public void Backup(string destination, CancellationToken cancellationToken = default) => BackupCore(destination, null, cancellationToken);

    /// <summary>将一致快照写入使用新密钥或口令的原生文件，可用于原有数据库加密和轮换密钥。</summary>
    /// <param name="destination">尚不存在的密文目标路径。</param>
    /// <param name="encryption">目标文件使用的凭据。</param>
    /// <param name="cancellationToken">发布备份前可取消。</param>
    public void BackupEncrypted(string destination, DatabaseEncryption encryption, CancellationToken cancellationToken = default)
        => BackupCore(destination, encryption ?? throw new ArgumentNullException(nameof(encryption)), cancellationToken);

    /// <summary>在快照保护期内构造并原子发布备份。</summary>
    /// <param name="destination">目标文件路径。</param>
    /// <param name="encryption">指定新凭据时重封装，否则保留源格式。</param>
    /// <param name="cancellationToken">备份的取消信号。</param>
    private void BackupCore(string destination, DatabaseEncryption? encryption, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string target = Path.GetFullPath(destination);
        if (File.Exists(target))
            throw new IOException("Backup destination already exists.");
        using var lease = new ReadLease(this);
        long length = _file is EncryptedLogFile encrypted ? encrypted.PhysicalPrefix(_scanOffset) : _scanOffset;
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (encryption is not null)
            {
                using var output = new EncryptedLogFile(temporary, FileMode.CreateNew, encryption);
                CopyAuthenticatedFrames(output, cancellationToken);
                output.Flush(true);
            }
            else
            {
                using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
                try
                {
                    long offset = 0;
                    while (offset < length)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int count = (int)Math.Min(buffer.Length, length - offset);
                        ReadAt(ReadHandle(), buffer.AsSpan(0, count), offset);
                        output.Write(buffer.AsSpan(0, count));
                        offset += count;
                    }
                    output.Flush(true);
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, target);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    /// <summary>逐帧校验并写入新的认证加密文件，避免明文临时副本。</summary>
    /// <param name="output">目标加密文件。</param>
    /// <param name="token">在事务边界检查的取消信号。</param>
    private void CopyAuthenticatedFrames(EncryptedLogFile output, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        ReadLog(header, 0);
        if (!header[..8].SequenceEqual(Magic) || BinaryPrimitives.ReadInt32LittleEndian(header[8..]) != 1 ||
            BinaryPrimitives.ReadInt32LittleEndian(header[12..]) != _generation)
            throw new InvalidDataException("Invalid source header during encrypted backup.");
        output.Write(header);
        byte[] buffer = [];
        try
        {
            for (long offset = HeaderSize; offset < _scanOffset;)
            {
                token.ThrowIfCancellationRequested();
                ReadLog(header, offset);
                int size = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (size < 4 || size > MaxFrame || BinaryPrimitives.ReadInt32LittleEndian(header[8..]) != ~size || size > _scanOffset - offset - FrameHeader)
                    throw new InvalidDataException("Invalid committed frame during encrypted backup.");
                int total = size + FrameHeader;
                if (buffer.Length < total)
                {
                    CryptographicOperations.ZeroMemory(buffer);
                    buffer = GC.AllocateUninitializedArray<byte>(total);
                }
                var frame = buffer.AsSpan(0, total);
                header.CopyTo(frame);
                ReadLog(frame[FrameHeader..], offset + FrameHeader);
                if (Crc32.Compute(frame[FrameHeader..]) != BinaryPrimitives.ReadUInt32LittleEndian(header[4..]))
                    throw new InvalidDataException("Checksum mismatch during encrypted backup.");
                ValidateFrame(frame);
                output.Write(frame);
                offset += total;
            }
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
}
