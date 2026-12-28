# PixelEdge design notes

## The problem

A site needs each picture in many sizes and formats. Making them all in advance wastes work and space; making them on request is slow and expensive. Two things go wrong in simple versions:

1. A page with a new picture becomes popular. Hundreds of requests for the same size arrive before the first one is done, and each of them renders it.
2. A process is killed while it writes. A cut-off image stays in the cache and is served for ever.

And whoever may upload files, or choose sizes, can try to overload the service on purpose.

## The approach

Every request is reduced to a canonical variant, which is also a file name. The variant is served from disk if it is there. If not, whoever gets its lock renders it, and everyone else waits for that.

| Part | File in `src/PixelEdge.Core` | Job |
|---|---|---|
| Canonical form | `ImageRequest.cs`, `Variant.cs`, `Negotiation.cs` | From a query to exactly one file name. Pure functions. |
| One render | `VariantMaker.cs` | Shared work in a process, the lock between processes. The core of the project. |
| Limits | `WorkGate.cs` | Slots for renders, places in the queue. |
| Store | `VariantStore.cs`, `StoreLocks.cs`, `VariantFile.cs` | Publishing, reading, eviction. |
| Uploads | `OriginalStore.cs` | Check first, then keep under the hash of the content. |
| Signatures | `UrlSigner.cs` | HMAC over the id and the parameters. |

`PixelEdge.Core` has no dependencies. `PixelEdge.Server` adds HTTP and libvips.

## Data model

There is no database. The folder is the whole state:

```
originals/ab/<sha256>              the uploaded bytes
originals/ab/<sha256>.json         width, height, format; written last, so without it the original does not exist
variants/ab/<sha256>/r1-640x427-inside-q80.webp
                                   48 bytes (mark, length, SHA-256), then the image
locks/000 ... fff                  empty files, locked while a variant is made or removed
tmp/000 ... fff                    at most one unfinished variant per lock
tmp/upload-<random>                unfinished uploads
```

## A burst for a new variant

```mermaid
sequenceDiagram
    participant C as 300 clients
    participant A as server A
    participant B as server B
    participant S as Shared folder
    par half of the clients
        C->>A: GET /i/{id}?w=640
        Note over A: signature, canonical form,<br/>not in the store:<br/>the first request starts work, the others join it
        A->>S: lock 3f2: got it
        A->>S: look again: still missing
    and the other half
        C->>B: GET /i/{id}?w=600
        Note over B: same canonical variant, 640 wide
        B->>S: lock 3f2: busy, try again soon
    end
    Note over A: wait for a slot, render
    A->>S: write tmp/3f2, flush, rename
    A-->>C: the image, from memory
    A->>S: free lock 3f2
    B->>S: the variant is there
    B-->>C: the image, from disk
```

If A dies anywhere in this, the operating system frees its lock. B gets it, finds no variant, overwrites `tmp/3f2` and renders. The clients of A see a broken connection, which is an error for them and not a short image, because every answer has a Content-Length.

## What happens when

| Event | Behaviour |
|---|---|
| The renderer dies | Another process takes over at once. One render is lost. |
| The renderer is slow | Others wait, up to 30 s, then answer 503 with Retry-After. Nobody starts a second render. |
| A render takes more than 20 s | libvips is told to stop. 503. The lock and the slot are freed when it has stopped. |
| Too much work is waiting | 503 at once for new variants. Stored variants and work in progress are still answered. |
| A client leaves | If nobody else waits and the render has not begun, the work is dropped. If it has begun, it is finished and stored. |
| The disk is full | The picture is delivered from memory and an error is logged. It will be rendered again next time. |
| A variant is evicted while it is sent | It cannot be. An open file is skipped. |
| A variant is evicted between two requests | It is rendered again. |
| An upload is broken, too large or another type | Refused before it gets its name. Dimensions are checked before a pixel is decoded, then every pixel is decoded once. |

## HTTP

- The URL contains the hash of the original, so an answer never changes: `max-age=31536000, immutable`.
- The ETag is the SHA-256 of the bytes. It is strong, equal on all servers, and lets any client check what it received.
- Without `fmt`, the format depends on the Accept header, and the answer says `Vary: Accept`. WebP is sent only to clients that name it.
- Accept headers differ between browsers, so a CDN that follows `Vary` keeps many copies. Reducing the header to "WebP or not" at the edge solves this; the reference project does the same.
- Ranges, `If-None-Match` and HEAD are done by ASP.NET Core on a stream of known length.

## Trade-offs

- **One disk instead of many machines.** File locks give an exact answer to "is the renderer alive?", but only on one machine.
- **Waiting instead of a smaller picture.** A client could get another size at once. That would be faster and could not be cached under this URL.
- **Bytes on disk instead of in memory.** Hot variants are read from the file cache of the operating system. A server restart costs nothing.
- **Limits are per process.** Two processes with two slots can render four images at once.

## Limits

- One machine, one local volume. Not for NFS or SMB.
- "Once" means once while the variant stays in the store, and once more if the process that made it died.
- Bit rot is not detected: the length of a file is checked on every read, its hash is not. A client can check it with the ETag.
- After a render timeout, the next request tries again and may take as long. Failures are not remembered.
- Only the first frame of animated files is used.
- No protection against someone who has the signing or the upload key.

## At 100 times the scale

1. A CDN in front, with the Accept header reduced to two values. Most requests would never arrive here.
2. Object storage instead of a folder. Publishing becomes a conditional PUT ("only if it does not exist"). Locks become leases with a fencing number, and now and then something is rendered twice.
3. Rendering in its own service with its own machines, fed by a queue, so that the servers that answer hits are not slowed down.
4. Each render in a sandboxed process with a memory limit.
5. An index of sizes and times of use, so that eviction does not have to list the folder.
