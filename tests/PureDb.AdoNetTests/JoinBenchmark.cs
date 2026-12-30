using System.Diagnostics;
using PureDb.AdoNet;

// Reproduce issue #1 with the same file mode, batch size, cursor and result checks.
internal static class JoinBenchmark
{
    internal static void Run(string folder)
    {
        using var connection = new PureDbConnection($"Data Source={Path.Combine(folder, "join.dbx")};Access=Shared;Durability=Full");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE users(id INTEGER PRIMARY KEY, name TEXT NOT NULL, balance INTEGER NOT NULL);
            INSERT INTO users VALUES(1, 'Dev', 0);
            CREATE TABLE orders(id INTEGER PRIMARY KEY, user_id INTEGER NOT NULL, created INTEGER NOT NULL,
                product TEXT NOT NULL, category TEXT NOT NULL, amount INTEGER NOT NULL);
            CREATE INDEX by_user ON orders(user_id, created DESC);
            CREATE INDEX by_time ON orders(created DESC, id DESC);
            """;
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO orders VALUES($id, 1, $id, 'Example', 'Sample', 18)";
        command.Parameters.AddWithValue("$id", 1L);
        for (int start = 1; start <= 100_000; start += 500)
        {
            using var tx = connection.BeginTransaction();
            command.Transaction = tx;
            for (int id = start; id < start + 500; id++)
            {
                command.Parameters[0].Value = (long)id;
                command.ExecuteNonQuery();
            }
            tx.Commit();
            command.Transaction = null;
        }
        Measure("single", "SELECT id, created, amount FROM orders WHERE id < $p0 ORDER BY id DESC LIMIT 50");
        Measure("join", """
            SELECT o.id, o.created, u.name, o.product, o.category, o.amount
            FROM orders o JOIN users u ON u.id = o.user_id
            WHERE o.id < $p0 ORDER BY o.id DESC LIMIT 50
            """);
        Measure("cte", """
            WITH recent AS (SELECT id, created, user_id, product, category, amount
                FROM orders WHERE id < $p0 ORDER BY id DESC LIMIT 50)
            SELECT o.id, o.created, u.name, o.product, o.category, o.amount
            FROM recent o JOIN users u ON u.id = o.user_id ORDER BY o.id DESC
            """);

        void Measure(string name, string sql)
        {
            var samples = new double[20];
            var allocations = new long[20];
            for (int i = -1; i < samples.Length; i++)
            {
                long start = Stopwatch.GetTimestamp(), bytes = GC.GetAllocatedBytesForCurrentThread();
                using (var query = connection.CreateCommand())
                {
                    query.CommandText = sql;
                    query.Parameters.AddWithValue("$p0", long.MaxValue);
                    using var reader = query.ExecuteReader();
                    for (int j = 0; j < 50; j++)
                        if (!reader.Read() || reader.GetInt64(0) != 100_000 - j ||
                            (reader.FieldCount == 6 && reader.GetString(2) != "Dev"))
                            throw new InvalidDataException("Unexpected page");
                    if (reader.Read())
                        throw new InvalidDataException("Too many rows");
                }
                if (i < 0) continue;
                samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                allocations[i] = GC.GetAllocatedBytesForCurrentThread() - bytes;
            }
            Console.WriteLine($"{name}: {samples.Order().ElementAt(10):F4} ms, {allocations.Order().ElementAt(10)} B/operation (calling thread)");
        }
    }
}
