# 4. Eviction that respects readers

**Context.** The variants may take only so much disk space. Removing the least recently used is easy. Doing it while other processes read, write and publish the same files is not, and the systems differ: Windows refuses to delete a file that is open, Linux deletes the name at once and keeps the data until the last reader has finished.

**Decision.** A file is removed only if two things succeed without waiting:
1. taking the lock of its variant, so nobody is making or publishing it, and
2. opening the file with `FileShare.None`, so nobody is reading it.

It is then deleted by closing that handle (`DeleteOnClose`), so no reader can come in between. If either step fails, the file is skipped until the next sweep.

This works the same on both systems. Readers open with `FileShare.Read`. On Windows that blocks the exclusive open. On Linux, .NET takes a shared `flock()` for it, which blocks the exclusive one.

One process at a time sweeps, down to 90% of the limit. A sweep runs every 30 seconds, and within a second after a process has added a tenth of the limit. The time of last use is the file's modification time, written at most once a minute per file. Access times are not used, because both systems often do not record them.

**Alternatives.**
- *Just delete.* On Linux the readers would be fine. On Windows it fails for open files, or, if they allow deletion, the name can stay blocked until the last reader is done.
- *An index in a database.* Exact sizes and order, but it has to be kept in step with the files, also after a crash. Here the folder is the only truth.
- *Remove before writing, so the limit is never exceeded.* It would make every render wait for a scan of the folder.

**Consequences.**
- The limit is soft. Between two sweeps the store can be larger, by at most what is rendered in that time, and by files that are being read.
- After an eviction, the next request renders again. "Once" means once for as long as the variant is in the store.
- A sweep lists all variants. That is fine for some hundred thousand files, not for many millions.
- Originals are never removed. Only holders of the upload key can add any.
