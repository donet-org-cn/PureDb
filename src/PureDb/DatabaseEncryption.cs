using System.Security.Cryptography;

namespace PureDb;

/// <summary>为原生加密文件提供来自密钥库的 256 位密钥或口令，文件各自生成随机盐。</summary>
public sealed class DatabaseEncryption
{
    private readonly byte[]? _key;
    private readonly string? _password;
    internal const int Iterations = 600_000;
    /// <summary>保存一种凭据，派生密钥时由文件盐将不同数据库隔离。</summary>
    /// <param name="key">由本对象独占的密钥副本。</param>
    /// <param name="password">调用方提供的口令。</param>
    private DatabaseEncryption(byte[]? key, string? password) => (_key, _password) = (key, password);

    /// <summary>使用来自密码学随机源或密钥库的 32 字节密钥。</summary>
    /// <param name="key">256 位二进制密钥，方法复制输入。</param>
    /// <returns>可供原生 KV、SQL 或 ADO.NET 打开数据库使用的凭据。</returns>
    public static DatabaseEncryption FromKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != 32)
            throw new ArgumentException("A native database key must contain exactly 32 bytes.", nameof(key));
        return new(key.ToArray(), null);
    }

    /// <summary>使用口令和每个数据库的独立随机盐，通过 PBKDF2-HMAC-SHA256 派生文件密钥。</summary>
    /// <param name="password">用于新建或打开数据库的非空口令。</param>
    /// <returns>可用于原生文件的口令凭据。</returns>
    public static DatabaseEncryption FromPassword(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        return new(null, password);
    }

    /// <summary>文件头记录的凭据类型，1 表示原始密钥，2 表示口令。</summary>
    internal int Kind => _key is null ? 2 : 1;

    /// <summary>为单个数据库文件派生独立文件密钥。</summary>
    /// <param name="salt">文件头中的随机盐。</param>
    /// <returns>由打开文件持有并在关闭时清除的 32 字节密钥。</returns>
    internal byte[] Derive(ReadOnlySpan<byte> salt)
    {
        byte[] result = new byte[32];
        if (_key is not null)
            HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, result, salt, "PureDb encrypted log v1"u8);
        else
            Rfc2898DeriveBytes.Pbkdf2(_password.AsSpan(), salt, result, Iterations, HashAlgorithmName.SHA256);
        return result;
    }
}
