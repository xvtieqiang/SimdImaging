namespace SimdImaging.Processing.Internal;

internal static partial class FloatScratch
{
    private const long DefaultExecutionLimit=64L<<20;
    private static readonly object ExecutionGate=new();
    private static readonly LinkedList<ExecutionCache> ExecutionIdle=new();
    private static long _executionRetained,_executionLimit=DefaultExecutionLimit;
    private static int _executionLeases;

    internal static long ExecutionRetainedBytes {get {lock(ExecutionGate) return _executionRetained;}}
    internal static long ExecutionRetainedBytesLimit {get {lock(ExecutionGate) return _executionLimit;}}
    internal static int ExecutionActiveLeases {get {lock(ExecutionGate) return _executionLeases;}}

    internal static void SetExecutionLimit(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock(ExecutionGate)
        {
            _executionLimit=bytes;
            while(_executionRetained>bytes && ExecutionIdle.Last is {} last)
            {
                _executionRetained-=last.Value.Bytes;
                last.Value.Free.Clear();ExecutionIdle.RemoveLast();
            }
        }
    }

    internal static void TrimExecution()
    {
        lock(ExecutionGate)
        {
            foreach(var cache in ExecutionIdle) cache.Free.Clear();
            ExecutionIdle.Clear();_executionRetained=0;
        }
    }

    internal static ExecutionLease RentExecution()
    {
        lock(ExecutionGate)
        {
            ExecutionCache cache;
            if(ExecutionIdle.First is {} first)
            {
                cache=first.Value;ExecutionIdle.RemoveFirst();_executionRetained-=cache.Bytes;
            }
            else cache=new ExecutionCache();
            _executionLeases++;
            return new ExecutionLease(cache);
        }
    }

    internal sealed class ExecutionCache
    {
        internal readonly List<float[]> Free=new();
        internal long Bytes;
    }

    /// <summary>Owns worker scratch independently of whichever ThreadPool thread executes the next block.
    /// The pool is touched only when acquiring or releasing a complete lease, never on a row-kernel rent.</summary>
    internal sealed class ExecutionLease(ExecutionCache cache):IDisposable
    {
        private bool _disposed;
        internal ExecutionScope Enter()
        {
            ObjectDisposedException.ThrowIf(_disposed,this);
            var scope=new ExecutionScope(cache,_free,_retainedBytes);
            _free=cache.Free;_retainedBytes=cache.Bytes;
            return scope;
        }

        public void Dispose()
        {
            if(_disposed) return;_disposed=true;
            lock(ExecutionGate)
            {
                _executionLeases--;
                if(cache.Bytes>_executionLimit || cache.Free.Count==0)
                {cache.Free.Clear();return;}
                while(ExecutionIdle.Last is {} last &&
                    (_executionRetained+cache.Bytes>_executionLimit || ExecutionIdle.Count>=64))
                {
                    _executionRetained-=last.Value.Bytes;last.Value.Free.Clear();ExecutionIdle.RemoveLast();
                }
                ExecutionIdle.AddFirst(cache);_executionRetained+=cache.Bytes;
            }
        }
    }

    internal readonly struct ExecutionScope(ExecutionCache cache,List<float[]>? previous,long bytes):IDisposable
    {
        public void Dispose()
        {
            cache.Bytes=_retainedBytes;
            _free=previous;_retainedBytes=bytes;
        }
    }
}
