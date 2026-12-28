using PixelEdge.Core;

namespace PixelEdge.Tests;

/// <summary>Requests for the same picture must have one variant, and no request may enlarge or distort.</summary>
public sealed class CanonicalFormTests
{
    private static readonly Original Photo = Of(3000, 2000);

    [Theory]
    [InlineData("w=640", "fmt=webp&w=640", "w=640&q=80", "w=640&fit=inside&dpr=1", "w=320&dpr=2", "w=600", "w=481&h=9000", "h=427", "h=400", "w=640&q=79", "w=640&h=427&fit=cover")]
    [InlineData("w=640&h=640&fit=cover", "h=320&fit=cover&w=320&dpr=2", "w=500&h=500&fit=cover")]
    [InlineData("w=3000", "", "w=9999", "h=9999", "w=2000&dpr=3", "h=2000", "w=2881")]
    [InlineData("w=2000&h=2000&fit=cover", "w=5000&h=5000&fit=cover", "w=2500&h=2500&fit=cover", "w=1000&h=1000&fit=cover&dpr=3")]
    [InlineData("w=640&fmt=png", "w=640&fmt=png&q=10", "w=640&fmt=png&q=95")]
    [InlineData("w=640&fmt=jpeg", "w=640&fmt=jpg")]
    public void Equivalent_requests_share_one_variant(params string[] queries) =>
        Assert.Single(queries.Select(query => Resolve(query, Photo).FileName).Distinct());

    [Fact]
    public void Requests_for_different_pictures_do_not()
    {
        string[] queries =
        [
            "w=640", "w=800", "w=640&h=100", "w=640&h=640&fit=cover", "w=640&h=300&fit=cover", "w=640&q=50", "w=640&fmt=png", "w=640&fmt=jpeg",
        ];
        Assert.Equal(queries.Length, queries.Select(query => Resolve(query, Photo).FileName).Distinct().Count());
        Assert.NotEqual(Resolve("w=640", Photo), Resolve("w=640", Photo with { Id = new string('b', 64) }));
    }

    [Theory]
    [InlineData("w=640", "r1-640x427-inside-q80.webp")]
    [InlineData("w=300&h=100&fit=cover&fmt=png", "r1-320x107-cover.png")]
    [InlineData("w=4000&h=1000&fit=cover&fmt=jpeg&q=3", "r1-3000x750-cover-q10.jpg")]
    public void Known_answers(string query, string expected) => Assert.Equal(expected, Resolve(query, Photo).FileName);

    /// <summary>50,000 random requests, including extreme shapes. The random numbers are the same in every run.</summary>
    [Fact]
    public void Every_result_fits_the_original_and_keeps_the_shape()
    {
        var random = new Random(8205);
        for (var i = 0; i < 50_000; i++)
        {
            int Side() => (int)Math.Pow(10, random.NextDouble() * 4) + random.Next(3);
            var original = Of(Side(), Side());
            var (boxWidth, boxHeight) = (Math.Min(Side(), 10_000), Math.Min(Side(), 10_000));
            var cover = random.Next(2) == 0;
            var query = $"w={boxWidth}&h={boxHeight}&fit={(cover ? "cover" : "inside")}";
            var variant = Resolve(query, original);
            var facts = original.Facts;
            var context = $"{query} of {facts.Width}x{facts.Height} gave {variant.FileName}";

            Assert.True(variant.Width >= 1 && variant.Width <= facts.Width && variant.Height >= 1 && variant.Height <= facts.Height, context);

            // Within half a pixel of the exact shape, unless a side hit the edge of the original or 1 pixel.
            var (shapeWidth, shapeHeight) = cover && variant.Fit == Fit.Cover ? (boxWidth, boxHeight) : (facts.Width, facts.Height);
            var exact = variant.Width * (double)shapeHeight / shapeWidth;
            Assert.True(Math.Abs(variant.Height - Math.Clamp(exact, 1, facts.Height)) <= 0.5001, context);

            if (!cover)
            {
                Assert.True(Variant.WidthSteps.Contains(variant.Width) || variant.Width == facts.Width, context);

                // Asking for exactly the result gives the result again.
                Assert.Equal(variant, Resolve($"w={variant.Width}", original));
            }
        }
    }

    [Theory]
    [InlineData("w=0")]
    [InlineData("w=-5")]
    [InlineData("w=+5")]
    [InlineData("w= 5")]
    [InlineData("w=1e3")]
    [InlineData("w=")]
    [InlineData("w=10001")]
    [InlineData("w=99999999999999999999")]
    [InlineData("q=0")]
    [InlineData("q=101")]
    [InlineData("dpr=1.7")]
    [InlineData("dpr=NaN")]
    [InlineData("fmt=avif")]
    [InlineData("fmt=../../x")]
    [InlineData("fit=fill")]
    [InlineData("w=5&fit=cover")]
    [InlineData("w=5&w=5")]
    [InlineData("W=5")]
    [InlineData("utm_source=x")]
    public void Anything_else_is_refused(string query) => Assert.Throws<BadRequestException>(() => Resolve(query, Photo));

    [Theory]
    [InlineData("image/avif,image/webp,image/apng,image/*,*/*;q=0.8", ImageFormat.Webp)]
    [InlineData("IMAGE/WEBP", ImageFormat.Webp)]
    [InlineData("image/webp;q=0.5", ImageFormat.Webp)]
    [InlineData("image/jpeg;q=0.4, image/webp;q=0.5", ImageFormat.Webp)]
    [InlineData("image/webp;q=0,*/*", ImageFormat.Jpeg)]
    [InlineData("image/webp;q=0.5,image/jpeg", ImageFormat.Jpeg)]
    [InlineData("image/webp;q=banana", ImageFormat.Jpeg)]
    [InlineData("image/*,*/*;q=0.8", ImageFormat.Jpeg)]
    [InlineData("*/*", ImageFormat.Jpeg)]
    [InlineData("text/html", ImageFormat.Jpeg)]
    [InlineData("", ImageFormat.Jpeg)]
    [InlineData(null, ImageFormat.Jpeg)]
    public void The_format_follows_the_accept_header(string? accept, ImageFormat expected)
    {
        Assert.Equal(expected, Negotiation.Choose(accept, hasAlpha: false));
        Assert.Equal(expected == ImageFormat.Webp ? expected : ImageFormat.Png, Negotiation.Choose(accept?.Replace("jpeg", "png"), hasAlpha: true));
    }

    [Fact]
    public void A_signature_covers_the_id_and_every_parameter_but_not_their_order()
    {
        var signer = new UrlSigner("an example key, not secret");
        var id = new string('a', 64);
        KeyValuePair<string, string>[] query = [new("w", "640"), new("fmt", "webp")];

        // Computed with: printf '%s\n%s' "$id" 'fmt=webp&w=640' | openssl dgst -sha256 -hmac 'an example key, not secret'
        const string expected = "442a19a8aa58b5c7666e06fedcaa79c3c5e658393417c91d4351e88f9243eb03";
        Assert.Equal(expected, signer.Sign(id, query));
        Assert.True(signer.IsValid(id, query.Reverse(), expected));

        Assert.False(signer.IsValid(new string('b', 64), query, expected));
        Assert.False(signer.IsValid(id, [new("w", "641"), new("fmt", "webp")], expected));
        Assert.False(signer.IsValid(id, query[..1], expected));
        Assert.False(signer.IsValid(id, [.. query, new("q", "80")], expected));
        Assert.False(signer.IsValid(id, query, null));
        Assert.False(signer.IsValid(id, query, expected[..63] + (expected[63] == '0' ? '1' : '0')));
        Assert.False(signer.IsValid(id, query, new string('z', 64)));
        Assert.False(new UrlSigner("another example key").IsValid(id, query, expected));
    }

    private static Original Of(int width, int height) => new(new string('a', 64), "unused", new ImageFacts(ImageFormat.Jpeg, width, height, false));

    private static Variant Resolve(string query, Original original) => Variant.Resolve(
        ImageRequest.Parse(query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=')).Select(p => KeyValuePair.Create(p[0], p[1]))),
        original,
        ImageFormat.Webp);
}
