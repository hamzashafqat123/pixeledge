# PixelEdge

An image service that resizes and converts pictures when they are asked for, makes each size once however many requests arrive, and serves it from disk afterwards. C# / .NET 8.

[![CI](https://github.com/hamzashafqat123/pixeledge/actions/workflows/ci.yml/badge.svg)](https://github.com/hamzashafqat123/pixeledge/actions/workflows/ci.yml) [![License: MIT](https://img.shields.io/badge/License-MIT-0e4f4a.svg)](LICENSE)

![Demo page: 300 requests to three processes caused one render](docs/screenshot.jpg)

This is a reference implementation for learning and discussion. It has not run in production. See [Limits](#limits).

Author: Hamza Shafqat · https://hamza-shafqat.pages.dev

## What it does

- Takes a JPEG, PNG or WebP file and delivers it in the width, shape, quality and format that the URL asks for.
- Runs as several server processes on one folder. A burst of requests for a new size leads to one render, not one per request or per process.
- Never sends a partial image as a success, even if the process that makes it is killed half way.
- Refuses decompression bombs, broken files and unsigned URLs, and answers 503 when too much work is waiting.
- Keeps the folder near a size limit without removing files that someone is reading.

## Why it's interesting

- **A dead renderer and a slow one are told apart without a timeout.** The lock is an open file. The operating system closes it when the process ends, so a crash frees it at once, and a slow render keeps it.
- **The tests kill real processes at chosen moments:** while rendering, with half a file written, and just before the rename. The clients of the other processes notice nothing but a delay.
- **"One render" is counted at the image library, not by the code that should ensure it.** Every call writes a line to a log before it begins.
- **Many ways to write a URL lead to one file.** Parameter order, defaults, pixel density, sizes between steps and sizes beyond the original all become one canonical name.
- **Eviction works the same on Windows and Linux,** although Windows will not delete an open file and Linux will.

## Architecture

```mermaid
flowchart LR
    client[Browsers, CDN] --> A & B
    subgraph A[Server process A]
        c1[Check signature,<br/>canonical form] --> m1[One piece of work<br/>per variant] --> r1[libvips,<br/>2 renders at once]
    end
    subgraph B[Server process B]
        c2[Check signature,<br/>canonical form] --> m2[One piece of work<br/>per variant] --> r2[libvips,<br/>2 renders at once]
    end
    m1 <-- lock file --> store[(Shared folder:<br/>originals, variants, locks)]
    m2 <-- lock file --> store
    r1 -- "temporary file, then rename" --> store
    r2 -- "temporary file, then rename" --> store
```

A request is reduced to a variant such as `r1-640x427-inside-q80.webp`. If that file exists, it is sent. If not, the first request takes the variant's lock, looks once more, renders, and publishes the file with a rename. All others wait for it, in the same process or in another.

The rule itself is in [`VariantMaker.cs`](src/PixelEdge.Core/VariantMaker.cs). [docs/DESIGN.md](docs/DESIGN.md) is a short tour with a sequence diagram and a list of what happens on each kind of failure. The decisions are in [docs/adr](docs/adr).

## How I know it works

| Guarantee | Test |
|---|---|
| One render per variant, over several processes | `OneRenderTests`: 300 requests to three processes, held until all of them are waiting; 1,200 requests for 40 variants with no barrier |
| Equivalent URLs share it | `OneRenderTests`, and `CanonicalFormTests` with 50,000 random requests |
| A slow renderer is not mistaken for a dead one | `A_slow_renderer_keeps_its_work` |
| A client never gets a partial or changed image as a success | `CrashTests`: a process killed at three exact moments, and 12 kills at random moments under load. The client compares each body with the SHA-256 in the ETag and decodes it |
| A file that is being read is not removed | `SlowReaderTests`: a client stops in the middle of a 12 MB image while another process tries to empty the store. `EvictionTests`: 1,500 requests to a store that is always too full |
| Work is limited, and abandoned work is dropped | `LimitTests` |
| Bombs, broken files, other types and path traversal are refused | `LimitTests` over HTTP, `CodecTests` on files |
| The picture is right | `CodecTests`: size, format, colours, all eight EXIF orientations, no GPS data left |

There are 110 tests: 91 in one process and 19 with real server processes. On Windows the suite passed 10 times in a row. On Linux (Ubuntu in WSL 2) the tests with real processes passed 5 times and the others 10 times, and then all of them once more while eight busy loops kept every CPU thread occupied.

Before that, the repeated runs on Linux found one test that failed now and then. The fault was in the test: it read a counter before the render had begun. It now waits for that. One change came after these runs, the colour conversion described under [Benchmark](#benchmark), with one more test; since then the whole suite has passed on Windows.

**Breaking it on purpose.** `scripts/mutation-check.ps1` copies the source to a temporary folder, breaks one rule at a time and runs the tests that should notice. The tests catch all 24 changes:

| Rule removed | Caught by |
|---|---|
| A lock between processes | 3 unit tests and 3 with real processes |
| A lock is never taken over from a living process | Both slow-holder tests, in memory and with real processes |
| A second look at the store after getting the lock | 2 unit tests and 2 with real processes |
| Requests in one process share their work | Queue, client-leaves and failure tests |
| Publishing with a rename | The process killed with half a file written |
| The length of a stored file is checked | File cut at every possible length |
| Files that are being read stay | Open file in one process; slow client of a real server |
| Files under a held lock stay | Sweep during a render |
| The least recently used go first | Order of eviction |
| The queue has a limit | Full queue, in memory and over HTTP |
| Renders at once have a limit | Full queue; client leaves |
| Work is dropped when its clients have left | Client leaves, in memory and over HTTP |
| A render has a time limit | Render that takes too long |
| A failed render is forgotten | Failure and next try |
| Nothing is enlarged | 50,000 random requests; known answers |
| Parameters become canonical | 3 unit tests; equivalent URLs on three servers |
| An id must be a hash | Path traversal over HTTP |
| Dimensions are checked in the header | Bombs, on files and over HTTP |
| EXIF orientation is applied | Seven of the eight orientations |
| An embedded colour profile is applied | Display P3 picture |
| Metadata is removed | All eight orientations |
| Uploads are decoded completely | Files cut short, on files and over HTTP |
| The signature is checked | Unsigned and changed URLs |
| `Vary: Accept` is sent | Negotiation over HTTP |

## Benchmark

Servers and clients on one laptop (Intel i5-8250U, 4 cores / 8 threads, 8 GB RAM, Windows 11), on battery and while other programs were running. One run. The program starts its own servers on free ports with a new store.

```powershell
dotnet run --project src/PixelEdge.Demo -c Release -- bench
```

**Cold.** One client, original of 2400 x 1600 pixels (JPEG, 671 KB), 20 new variants per row. This includes the flush to disk.

| New variant | Median | Worst |
|---|---|---|
| JPEG, 320 px wide | 111 ms | 130 ms |
| JPEG, 1200 px wide | 167 ms | 252 ms |
| WebP, 320 px wide | 120 ms | 180 ms |
| WebP, 1200 px wide | 342 ms | 472 ms |
| PNG, 1200 px wide | 267 ms | 303 ms |

**Warm.** 16 clients, one stored variant of 4 KB, 5 seconds.

| Answer | Per second | Median | 99th percentile |
|---|---|---|---|
| 200 with the image | 2,024 | 6.1 ms | 29.3 ms |
| 304 without a body | 1,564 | 9.2 ms | 29.2 ms |

A 304 is not faster here. Both open the file and read its header, and the image is so small that sending it costs nothing noticeable. In three runs the first number was between 1,383 and 2,560 and the second between 1,564 and 1,791, so the difference is noise. What a 304 saves is bandwidth.

**Burst.** 300 requests at once to three processes for one new variant (WebP, 1200 px), 10 rounds. Each round caused 1 render. The last answer came after 698 ms (median) and 735 ms (worst).

**Memory.** Peak working set of one server that makes 8 variants (WebP, 1200 px) of an original with 24 megapixels:

| Renders at once | Baseline JPEG | Progressive JPEG |
|---|---|---|
| idle, before any image | 56 MB | 57 MB |
| 1 | 93 MB | 161 MB |
| 2 (default) | 117 MB | 251 MB |
| 4 | 167 MB | 435 MB |

A progressive JPEG has to be held in memory as a whole, so it needs about 90 MB per render. That is the number to plan with.

The benchmark was worth writing. It showed that every render went through an exact colour conversion, also for pictures without a colour profile. Without that, a JPEG of 1200 px takes 167 ms instead of 519 ms.

## Tech stack

C# 12, .NET 8, ASP.NET Core minimal APIs, Swagger, xUnit. Images: [libvips](https://www.libvips.org/) (LGPL) through [NetVips](https://github.com/kleisauke/net-vips) (MIT). No database, no Redis. `PixelEdge.Core` has no dependencies.

## API overview

Swagger UI is at `/swagger` on every server.

| Method | Path | Purpose |
|---|---|---|
| GET, HEAD | `/i/{id}?...&sig=` | An image. |
| POST | `/originals` | Upload a file as the request body, with `Authorization: Bearer <upload key>`. Returns the id, which is the SHA-256 of the file. |
| GET | `/status` | Counters of this process. |
| GET | `/health` | The process is up. |

| Parameter | Values |
|---|---|
| `w`, `h` | 1 to 10000. The result has the next of 19 widths, and is never larger than the original. |
| `fit` | `inside` (default): the whole picture. `cover`: fills the shape of `w` x `h` and cuts off the rest. |
| `q` | 1 to 100, default 80, rounded to a multiple of 5 between 10 and 95. |
| `fmt` | `auto` (default): WebP if the Accept header names it, else JPEG, or PNG for transparent pictures. Or `webp`, `jpeg`, `png`. |
| `dpr` | 1, 1.5, 2 or 3. Multiplies `w` and `h`. |

To sign a URL, take the id, a line feed, and the parameters sorted by name. In PHP:

```php
$query = 'fmt=webp&w=640';   // sorted by name
$url = "/i/$id?$query&sig=" . hash_hmac('sha256', "$id\n$query", $signingKey);
```

`X-PixelEdge-Variant` names the canonical variant. `X-PixelEdge-Via` says `render`, `join` (waited for a render that was already going on) or `hit`.

| Error | Meaning |
|---|---|
| 400 | A parameter or the id is not valid. |
| 401, 403 | The upload key is wrong; the URL has no valid signature. |
| 404 | There is no such original. |
| 413, 415, 422 | The upload is too large in bytes or pixels; another type; damaged. |
| 503 | Too much work is waiting, or it took too long. `Retry-After` says when to come back. |

Errors are `application/problem+json` and are not cached.

## Run locally

Needs the .NET 8 SDK and nothing else. From this folder in PowerShell:

```powershell
dotnet run --project src/PixelEdge.Demo -c Release
```

This draws four sample pictures, starts three servers on ports 8205, 8215 and 8225 with one store in the temporary folder, and serves the demo page at http://127.0.0.1:8205. Ctrl+C stops everything.

With the demo running, in a second window. The second and third line ask two servers for the same variant in different words:

```powershell
$id = (Invoke-RestMethod http://127.0.0.1:8205/demo/samples)[0].id
curl.exe -s -o one.webp -D - "http://127.0.0.1:8215$(Invoke-RestMethod "http://127.0.0.1:8205/demo/sign/${id}?w=960&fmt=webp")"
curl.exe -s -o two.webp -D - "http://127.0.0.1:8225$(Invoke-RestMethod "http://127.0.0.1:8205/demo/sign/${id}?w=480&dpr=2&fmt=webp")"
curl.exe -H "Authorization: Bearer demo-upload-key-not-secret" -H "Content-Type: image/webp" --data-binary "@one.webp" http://127.0.0.1:8205/originals
```

To run a server of your own, set `PixelEdge__SigningKey`, `PixelEdge__UploadKey` and `PixelEdge__Store`. The other settings are in [`PixelEdgeOptions.cs`](src/PixelEdge.Core/PixelEdgeOptions.cs).

## Run tests

```powershell
dotnet test PixelEdge.sln -c Release
```

The mutation check takes about 50 minutes:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\mutation-check.ps1
```

## Run with Docker

```powershell
copy .env.example .env
docker compose up --build
```

Two servers in two containers share one volume. The demo page is on port 8205, the second server on 8215. The compose file has the demo switched on, which signs URLs for anyone. There is no Docker on the laptop this was written on. The `docker` job in CI starts both containers, sends a burst to both, and kills one while they are rendering.

## Project structure

```
src/PixelEdge.Core          Canonical form, one render, store, limits, signatures. No dependencies.
src/PixelEdge.Server        HTTP, libvips, sweeper, demo page and sample pictures.
src/PixelEdge.Demo          Starts three local servers. Benchmark.
tests/PixelEdge.Tests       Rules, store, coordination and image library, in one process.
tests/PixelEdge.ProcessTests  Real servers on one store: bursts, kills, eviction, hostile input.
scripts/                    Mutation check.
docs/                       Design notes and decision records.
```

## Limits

- All servers must share one local disk: one machine, or containers with one volume. A network share is not supported.
- "Once" means once while the variant is in the store. After an eviction it is rendered again. If the renderer is killed, its work is lost and done again.
- The limits on renders and queue are per process.
- The size limit of the store is soft, and originals are never removed.
- Image decoding runs inside the server process. A bug in a native decoder could take that process down.
- A signed URL is valid until the key is changed.
- No AVIF, no animation (only the first frame), and cropping is always centred.

More in [docs/DESIGN.md](docs/DESIGN.md#limits).

## What I'd add next

- Rendering in a separate process with a memory limit, to contain bugs in decoders.
- Object storage with conditional writes, so that servers can run on several machines.
- AVIF, with its own limits because encoding is slow.
- Two valid signing keys at a time, so that a key can be changed without a break.

## Prior art

- [Dynamic Image Transformation for Amazon CloudFront](https://github.com/aws-solutions/dynamic-image-transformation-for-amazon-cloudfront) by AWS solves the same problem for the AWS cloud, with Lambda or containers behind CloudFront. I read its README files, its changelog, the names of some tests and a number of issues, not its source code. They gave me a checklist: strangers who invent sizes ([#221](https://github.com/aws-solutions/dynamic-image-transformation-for-amazon-cloudfront/issues/221)), results that are made again because only the CDN keeps them ([#64](https://github.com/aws-solutions/dynamic-image-transformation-for-amazon-cloudfront/issues/64), [#304](https://github.com/aws-solutions/dynamic-image-transformation-for-amazon-cloudfront/issues/304)), pictures that come out turned when EXIF data is lost ([#495](https://github.com/aws-solutions/dynamic-image-transformation-for-amazon-cloudfront/issues/495), [#578](https://github.com/aws-solutions/dynamic-image-transformation-for-amazon-cloudfront/issues/578)), a pixel limit that must be checked before decoding, signatures compared in constant time, and Accept headers that spoil the hit rate of a CDN. It is far larger: many more operations, origins, policies and an admin interface. PixelEdge does one thing it leaves to the CDN: it stores the results itself and makes sure that each is made once.
- [RFC 9110](https://www.rfc-editor.org/rfc/rfc9110) and [RFC 9111](https://www.rfc-editor.org/rfc/rfc9111) for negotiation, validators, ranges and caching, and [RFC 8246](https://www.rfc-editor.org/rfc/rfc8246) for `immutable`.

No code was copied from any of these.
