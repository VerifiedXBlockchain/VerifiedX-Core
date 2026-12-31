namespace VerifiedXCore.Services
{
    /// <summary>The validator and caster hubs give competing blocks time to arrive. Task.Delay would need a pool
    /// worker to wake them, even when both validation locks are free. One alarm for both hubs resumes the caller
    /// directly, with its own execution context. Only blocks already checked and staged reach this point.</summary>
    internal static class BlockProcessingDelay
    {
        private static readonly PriorityQueue<TaskCompletionSource, long> Alarms = new();

        static BlockProcessingDelay()
        {
            var alarm = new Thread(Wake) { IsBackground = true, Name = "Staged block delay" };
            alarm.UnsafeStart();
        }

        internal static Task WaitAsync(int milliseconds)
        {
            if (milliseconds <= 0) return Task.Delay(milliseconds);
            lock (Alarms)
            {
                // The staging map may already have been drained by another hub. Bound outstanding alarms too.
                if (Alarms.Count >= BlockStaging.MaxStagedBlocks) return Task.Delay(milliseconds);
                var alarm = new TaskCompletionSource();
                Alarms.Enqueue(alarm, Environment.TickCount64 + milliseconds);
                Monitor.Pulse(Alarms);
                return alarm.Task;
            }
        }

        private static void Wake()
        {
            while (true)
            {
                TaskCompletionSource alarm;
                lock (Alarms)
                {
                    while (true)
                    {
                        if (!Alarms.TryPeek(out _, out var due))
                        {
                            Monitor.Wait(Alarms);
                            continue;
                        }
                        var left = due - Environment.TickCount64;
                        if (left <= 0) break;
                        Monitor.Wait(Alarms, (int)left);
                    }
                    alarm = Alarms.Dequeue();
                }
                // Complete outside the lock. The continuation can take the validation lock on this thread.
                alarm.SetResult();
            }
        }
    }
}
