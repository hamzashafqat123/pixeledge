# 1. One render per variant: a lock file and a rename

**Context.** Several server processes share one folder. When a new variant is asked for on all of them at once, one process must render it and the others must wait. The one that renders can die at any moment, or be slow. Those two cases must not be confused.

**Decision.** Three rules.

1. **Only the holder of a lock renders.** A lock is a file opened with `FileShare.None`. The operating system closes it when the process ends, however it ends. So a dead holder frees the lock at once, and a slow one keeps it for as long as it lives. No timeout has to be guessed.
2. **After getting the lock, look in the store again.** Someone may have finished while we waited.
3. **Write to a temporary file, flush it, then rename.** A rename within one volume is atomic on Windows and Linux. A file that has the final name is complete.

Inside one process, requests for the same variant share one piece of work (`VariantMaker`), so at most one of them competes for the lock.

Details that matter:
- There are 4,096 lock files and a variant's name is hashed to one of them. They are never deleted. Deleting lock files is unsafe on Linux: one process can lock a file that another has just unlinked, while a third creates and locks a new one with the same name.
- Each lock has one temporary file. Whoever holds the lock owns it, so the next holder simply overwrites what a dead process left behind.
- The length of the image is stored in front of it. If a power failure keeps the name but loses the data, the file counts as missing and is made again.
- On Linux, .NET uses `flock()` for this. It silently does nothing on some network file systems, so each server tries to lock one file twice when it starts, and refuses to run if both succeed.

**Alternatives.**
- *A lock file with a time in it (a lease).* It works on network storage, but the time limit is a guess. Too short, and a slow render is done twice; too long, and a crash blocks a variant.
- *Redis or a database for locks.* It would work across machines, but also needs a lease, plus one more service that can fail.
- *Rendering twice and letting the last rename win.* Always correct for clients, and simple. But the burst that this service is for would cost one render per process.
- *One owner per variant by hashing*, as in a distributed cache. Then a server that is down matters, and each server must know the others.

**Consequences.**
- All servers must see the same local disk: processes on one machine, or containers with one volume. A network share is not supported.
- Waiting for another process is polling, every 10 to 100 ms. A waiter can notice a finished variant up to 0.1 s late.
- Two variants whose names hash to the same lock are not rendered at the same time. With 4,096 locks and a few renders at once this is rare and costs only time.
- If the image library hangs and ignores the request to stop, its variant stays locked until that process is restarted. Others get 503 after the wait limit. That is the price of never mistaking slow for dead.
