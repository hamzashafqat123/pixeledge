# 3. libvips as the image library

**Context.** The library decodes files from strangers, so it needs limits, and it must be possible to stop it. It has to run on Windows and in a Linux container. Its licence must allow this project to be MIT, and to be used by companies.

**Decision.** libvips, through NetVips.

- **It can be stopped.** A render checks a flag after every small group of tiles. In a trial on a 36-megapixel JPEG that takes about 1.9 s, it stopped 23 to 35 ms after being told to. Without this, a timeout would only stop waiting, while the work went on.
- **It works in strips.** Pixels flow through the pipeline a few rows at a time, and a JPEG is decoded at a reduced size when the result is small. The benchmark in the README shows the memory use.
- **Licence.** NetVips is MIT. libvips is LGPL 2.1 or later and is loaded as a separate library, which the LGPL allows for programs of any licence. The native packages contain other libraries under their own licences, listed in the package.
- **Native parts.** They come as NuGet packages per platform, so nothing is installed on the system.

Only its JPEG, PNG and WebP readers are used. The first bytes of a file decide which one is called. libvips could open many more types, and its functions marked as unsafe for untrusted input are switched off.

**Alternatives.**
- *ImageSharp.* Pure C#, so no native parts and memory safe, which is a real advantage here. Since version 3 it has a split licence: free for open source and small companies, paid for others. Whoever used this project would have to check which case they are.
- *SkiaSharp.* MIT, widely used, native parts for both systems. A decode or encode is one call that cannot be interrupted, and apart from the coarse steps that JPEG offers, resizing needs the whole decoded source in memory.
- *A separate process per render.* Could be killed at any moment and given a memory limit, and a crash in a decoder would not take the server down. It costs a process start and its memory for every render. It would be the next step if uploads came from the public.

**Consequences.**
- A bug in a native decoder could crash the server process, or worse. Uploads need a key, and other processes go on (tested), but the package must be kept up to date.
- A picture with an embedded colour profile takes longer, because its colours are converted exactly. Others skip that step.
- libvips stops only between tiles. A single slow step inside a decoder or encoder is finished first.
- The same request may give other bytes after an update of libvips. The name of a variant contains a renderer version for this case; raising it makes all variants new.
- AVIF is left out. The library supports it, but encoding is much slower, and the limits here would need another look.
