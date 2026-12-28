# 2. Signed URLs, and widths in steps

**Context.** Anyone who can write `?w=1`, `?w=2` and so on can order as many renders as he likes. This was asked for in the reference project too ([issue 221](https://github.com/aws-solutions/dynamic-image-transformation-for-amazon-cloudfront/issues/221)). The usual answers are an allow-list of sizes and signed URLs.

**Decision.** Both, for different reasons.

- **Every image URL carries an HMAC-SHA256** of the id and all parameters, sorted by name. The site makes its URLs on its own server. Nobody else can make a new one, and without a valid signature nothing is read from the disk. Checking takes constant time.
- **Widths go up to the next of 19 steps**, quality to a multiple of 5, and nothing is enlarged. This is not a protection. It keeps a site with many layouts from filling its own store with pictures that differ by a few pixels.

The signature covers what is in the URL, not the canonical form. A site can sign without knowing the steps, the size of the original or any other rule of this service. Two URLs for the same picture have different signatures and still lead to one variant.

Unknown and repeated parameters are errors, even when signed. If they were ignored, `&x=1` would be a new entry in every cache in front of this service.

**Alternatives.**
- *Only an allow-list of sizes.* No key to look after, and browsers can build URLs themselves. But width, height, shape, quality and format multiply: 19 widths, 19 heights and 18 qualities are already 6,498 variants per original and format, all open to everyone.
- *A rate limit per client.* Helps against one address, not against many.
- *An expiry time in the URL.* Useful for private images, but it would change the URL and so defeat the caches. Images here are public.

**Consequences.**
- The site needs a few lines of code on its server; the README shows them. A static page needs its URLs made at build time.
- Whoever has a signed URL can use it for ever. Changing the key changes every URL, and so empties the caches in front.
- The result can be up to one step larger than asked for. The browser scales it down.
