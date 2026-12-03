using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using PureDb;

// 兼容 v1 的追加式内嵌索引实验。仅用于生成的 SQL 样本，不改变引擎格式。
internal static class CheckpointLayout
{
    internal static async Task Run(string fixture, string report, int generations)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(generations, 1);
        string source = Path.Combine(Path.GetFullPath(fixture), "sql.pdb");
        string work = NativeStorage.WorkDirectory(report);
        var footprints = new List<object>();
        var backups = new List<object>();
        try
        {
            string external = Path.Combine(work, "external.pdb"), embedded = Path.Combine(work, "embedded.pdb");
            foreach (string path in new[] { external, embedded })
                foreach (string suffix in new[] { "", ".pidx", ".sidx-1-1" })
                    File.Copy(source + suffix, path + suffix);
            for (int i = 1; i <= generations; i++)
            {
                foreach (string path in new[] { external, embedded })
                {
                    using (var sql = new SqlDatabase(path))
                    {
                        await sql.ExecuteAsync("UPDATE records SET index_key=@k WHERE id=0",
                            new Dictionary<string, object?> { ["k"] = 500L + i });
                        await sql.CheckpointAsync();
                    }
                    if (path == embedded)
                        await AppendIndexes(path);
                }
                long externalBytes = Directory.EnumerateFiles(work, "external.pdb*").Sum(f => new FileInfo(f).Length);
                footprints.Add(new { Generation = i, ExternalBytes = externalBytes, EmbeddedBytes = new FileInfo(embedded).Length });
            }

            for (int round = -1; round < 5; round++)
                foreach (string path in round % 2 == 0 ? new[] { external, embedded } : new[] { embedded, external })
                {
                    string copy = Path.Combine(work, "backup.pdb");
                    using (var db = new Database(path))
                    {
                        long begin = Stopwatch.GetTimestamp();
                        db.VerifyIntegrity();
                        long verified = Stopwatch.GetTimestamp();
                        db.Backup(copy);
                        long finished = Stopwatch.GetTimestamp();
                        if (round >= 0)
                            backups.Add(new { Round = round, Layout = Path.GetFileNameWithoutExtension(path),
                                VerifyMs = Stopwatch.GetElapsedTime(begin, verified).TotalMilliseconds,
                                BackupMs = Stopwatch.GetElapsedTime(verified, finished).TotalMilliseconds });
                    }
                    if (round == -1)
                    {
                        using var sql = new SqlDatabase(copy, new() { Storage = new() { VerifyOnOpen = true } });
                        if (!Equals(sql.Query("SELECT index_key FROM records WHERE id=0").Rows.Single()[0], 500L + generations))
                            throw new InvalidDataException("Committed value did not survive standalone recovery.");
                    }
                    foreach (var file in Directory.EnumerateFiles(work, "backup.pdb*"))
                        File.Delete(file);
                }
            File.WriteAllText(report, JsonSerializer.Serialize(new { Generations = generations, Footprints = footprints, Samples = backups },
                new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static async Task AppendIndexes(string path)
    {
        byte[] primary = File.ReadAllBytes(path + ".pidx"), secondary = File.ReadAllBytes(path + ".sidx-1-1");
        const int footerSize = 24, operationHeader = 24;
        byte[] payload = new byte[checked(primary.Length + secondary.Length + footerSize)];
        primary.CopyTo(payload, 0);
        secondary.CopyTo(payload, primary.Length);
        // 16 字节帧头、4 字节操作数、24 字节 PUT 头之后就是可按绝对偏移直接读取的索引页。
        long primaryStart = new FileInfo(path).Length + 16 + 4 + operationHeader;
        int footer = payload.Length - footerSize;
        "PDBEXP01"u8.CopyTo(payload.AsSpan(footer));
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(footer + 8), primaryStart);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(footer + 16), primaryStart + primary.Length);
        using (var db = new Database(path))
        {
            // 样本使用 SQL 分配的记录 ID。空闲键在同一事务里写入并删除，旧引擎也能完整重放。
            if (db.Get(long.MinValue) is not null)
                throw new InvalidDataException("Expected an unused fixture key.");
            await db.WriteAsync([Mutation.Put(long.MinValue, 0, payload), Mutation.Delete(long.MinValue)]);
        }
        using var input = File.OpenRead(path);
        input.Seek(-operationHeader - footerSize, SeekOrigin.End);
        var locator = new byte[footerSize];
        input.ReadExactly(locator);
        if (!locator.AsSpan(0, 8).SequenceEqual("PDBEXP01"u8))
            throw new InvalidDataException("Embedded checkpoint footer mismatch.");
        int at = 8;
        foreach (var index in new[] { primary, secondary })
        {
            input.Position = BinaryPrimitives.ReadInt64LittleEndian(locator.AsSpan(at));
            input.ReadExactly(payload.AsSpan(0, index.Length));
            if (!payload.AsSpan(0, index.Length).SequenceEqual(index))
                throw new InvalidDataException("Embedded index pages differ from the published index.");
            at += 8;
        }
    }
}
