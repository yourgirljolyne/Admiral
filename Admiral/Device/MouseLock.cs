namespace Admiral;

/// <summary>
/// One lock for the SCIMITAR mouse's file handle, shared by Admiral and DeckMapper (a named mutex, so it works across
/// programs). Both use handle 2 on the mouse; two programs opening files on it at once would read each other's files.
/// Separate from <see cref="KeyboardLock"/>: the mouse and the keyboard have their own handles.
/// </summary>
/// <remarks>Same mechanics as KeyboardLock: a small dedicated thread owns the mutex (a mutex is thread-affine).</remarks>
public static class MouseLock
{
    public const string Name = "ScimitarEliteSE.FileHandle";
    public static TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);

    public static async Task<IDisposable> AcquireAsync()
    {
        var got = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            using var m = new Mutex(false, Name);
            bool owned;
            try { owned = m.WaitOne(Timeout); }
            catch (AbandonedMutexException) { owned = true; }
            got.SetResult(owned);
            if (!owned) return;
            release.Wait();
            m.ReleaseMutex();
        }) { IsBackground = true, Name = "mouse file lock" };
        thread.Start();
        if (!await got.Task)
            throw new BragiException("Another program has been using the mouse's files for too long. Try again in a moment.");
        return new Held(release);
    }

    private sealed class Held(ManualResetEventSlim release) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) release.Set(); }
    }
}
