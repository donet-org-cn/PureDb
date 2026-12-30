namespace PureDb.AdoNet;

/// <summary>在创建事务前串行准入共享同一队列的进程内写入，保留引擎的版本检查。</summary>
/// <remarks>为每个数据库共享一个实例。队列之外的写入仍会产生冲突。回调仅调用一次，失败不自动重试。</remarks>
public sealed class PureDbWriterQueue
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AsyncLocal<bool> _entered = new();

    /// <summary>等待写入名额，开始事务并在回调成功后提交。异常或提交前取消将释放事务及名额。</summary>
    /// <param name="connection">已打开的连接，调用结束前不能由其他操作使用。</param>
    /// <param name="write">在传入的事务中执行命令。请勿自行结束事务或递归使用同一队列。</param>
    /// <param name="cancellationToken">取消等待或通知回调取消，已准入的提交遵循存储层的取消规则。</param>
    /// <returns>事务提交完成后结束的任务，冲突和其他错误直接返回给调用方。</returns>
    public async Task ExecuteAsync(PureDbConnection connection, Func<PureDbTransaction, CancellationToken, Task> write,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(write);
        if (_entered.Value)
            throw new InvalidOperationException("Cannot re-enter the same writer queue.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _entered.Value = true;
            cancellationToken.ThrowIfCancellationRequested();
            using var transaction = (PureDbTransaction)connection.BeginTransaction();
            await write(transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _entered.Value = false;
            _gate.Release();
        }
    }
}
