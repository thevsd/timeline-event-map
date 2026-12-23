using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SkiaSharp;

// How big and how many, from the "Limits" section of appsettings.json. Checked on start. How fast (upload rate,
// decodes at once) is in the "Throttle" section, ThrottleOptions.
public class LimitsOptions
{
    // Per timeline: portraits (people's pictures; event pictures are https links) and the JSON once images are links.
    public int PortraitsPerTimeline { get; set; }
    public int TimelineTextBytes { get; set; }
    // Per user: saved timelines. With PortraitsPerTimeline and UnusedPerUser it also caps the pictures one account
    // keeps (10 x 200 + 200 = 2,200), so there is no byte cap per user.
    public int TimelinesPerUser { get; set; }
    // Per image upload: the file as sent, and width x height read from its header before decoding
    // (16,777,216 = 4096 x 4096; a 1 MB file can claim far more pixels and exhaust memory when decoded).
    public int UploadBytes { get; set; }
    public long MaxSourcePixels { get; set; }
    // Stored images are re-encoded to WebP at most this many px on the longer side.
    public int OutputPixels { get; set; }
    // Uploaded images no saved timeline uses: at most UnusedPerUser per user, deleted after UnusedGrace.
    public int UnusedPerUser { get; set; }
    public TimeSpan UnusedGrace { get; set; }

    public bool Valid => PortraitsPerTimeline > 0 && TimelineTextBytes > 0 && TimelinesPerUser > 0 && UploadBytes > 0 && MaxSourcePixels > 0
        && OutputPixels > 0 && UnusedPerUser > 0 && UnusedGrace > TimeSpan.Zero;
}

// Portraits as small WebP files in Postgres, owner-only. Timelines link them as /api/images/{id}.
public static class Images
{
    public const string UrlPrefix = "/api/images/";
    // Quality the browser's own encoder starts with (src/store/images.ts).
    const int WebpQuality = 82;
    static readonly SKEncodedImageFormat[] Accepted = [SKEncodedImageFormat.Jpeg, SKEncodedImageFormat.Png, SKEncodedImageFormat.Webp];
    static SemaphoreSlim? decodes;

    public static void MapImages(this IEndpointRouteBuilder app)
    {
        // The numbers the browser needs (import warning, Save check), so the front end keeps no copies.
        app.MapGet("/api/limits", (IOptions<LimitsOptions> o, IOptions<ThrottleOptions> t) => new
        {
            o.Value.PortraitsPerTimeline,
            o.Value.TimelineTextBytes,
            o.Value.TimelinesPerUser,
            o.Value.UploadBytes,
            t.Value.UploadsInProgress,
        });

        var g = app.MapGroup("/api/images").RequireAuthorization();

        // Body: the image file itself (JPEG, PNG or WebP). Answers { url }. The same file again answers the same url.
        g.MapPost("/", async (HttpContext http, ClaimsPrincipal me, AppDb db, IOptions<LimitsOptions> opt, IOptions<ThrottleOptions> throttle) =>
        {
            var o = opt.Value;
            var owner = Owner(me);
            http.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = o.UploadBytes;
            var file = new MemoryStream();
            try { await http.Request.Body.CopyToAsync(file); }
            catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return Problem($"Images can be at most {o.UploadBytes / 1_000_000.0:0.#} MB.", StatusCodes.Status413PayloadTooLarge);
            }
            var hash = SHA256.HashData(file.GetBuffer().AsSpan(0, (int)file.Length));

            if (await Existing(db, owner, hash) is { } known) return Results.Ok(new { url = UrlPrefix + known });
            if (await UnusedCount(db, owner, o.UnusedGrace) >= o.UnusedPerUser)
                return Problem("Too many uploaded images not saved in any timeline yet. Save, or try again tomorrow.", StatusCodes.Status409Conflict);

            file.Position = 0;
            var (webp, problem) = await Normalize(file, o, throttle.Value.DecodesOrCores);
            if (problem is not null) return problem;
            var id = Guid.NewGuid();
            db.Images.Add(new Image { Id = id, OwnerId = owner, Hash = hash, Bytes = webp!, SeenAt = DateTimeOffset.UtcNow });
            try { await db.SaveChangesAsync(); }
            // The same file uploaded twice at once: the other request stored it first.
            catch (DbUpdateException)
            {
                if (await Existing(db, owner, hash) is not { } raced) throw;
                id = raced;
            }
            return Results.Ok(new { url = UrlPrefix + id });
        }).RequireRateLimiting("image-upload");

        // Never changes for an id, so the browser may keep it.
        g.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal me, AppDb db, HttpResponse res) =>
        {
            var bytes = await db.Images.Where(i => i.Id == id && i.OwnerId == Owner(me)).Select(i => i.Bytes).FirstOrDefaultAsync();
            if (bytes is null) return Results.NotFound();
            res.Headers.CacheControl = "private, max-age=31536000, immutable";
            return Results.File(bytes, "image/webp");
        });
    }

    // Check the header, then decode and re-encode to OutputPixels WebP: proves it is an image, drops metadata (GPS).
    // At most `decodesAtOnce` run at the same time on the whole server (the first call sets it).
    public static async Task<(byte[]? Webp, IResult? Problem)> Normalize(Stream file, LimitsOptions o, int decodesAtOnce)
    {
        using var codec = SKCodec.Create(file);
        if (codec is null || !Accepted.Contains(codec.EncodedFormat))
            return (null, Problem("This is not a JPEG, PNG or WebP image.", StatusCodes.Status415UnsupportedMediaType));
        var (w, h) = (codec.Info.Width, codec.Info.Height);
        if ((long)w * h > o.MaxSourcePixels)
            return (null, Problem($"This image is {w} x {h} px; at most {o.MaxSourcePixels:N0} px in total are accepted.", StatusCodes.Status413PayloadTooLarge));

        var gate = decodes ?? Interlocked.CompareExchange(ref decodes, new SemaphoreSlim(decodesAtOnce), null) ?? decodes!;
        await gate.WaitAsync();
        try
        {
            using var full = SKBitmap.Decode(codec);
            if (full is null) return (null, Problem("This image could not be read.", StatusCodes.Status415UnsupportedMediaType));
            var scale = Math.Min(1.0, (double)o.OutputPixels / Math.Max(w, h));
            var size = new SKSizeI(Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)));
            using var small = scale < 1 ? full.Resize(size, new SKSamplingOptions(SKCubicResampler.Mitchell)) : null;
            using var image = SKImage.FromBitmap(small ?? full);
            using var data = image.Encode(SKEncodedImageFormat.Webp, WebpQuality);
            return (data.ToArray(), null);
        }
        finally { gate.Release(); }
    }

    // On timeline save: every picture (people's and events' "image") must be an https link or one of this user's
    // /api/images links; no data: URL left (the app uploads those on Save); at most PortraitsPerTimeline uploaded ones.
    public static async Task<(Guid[] Ids, IResult? Problem)> CheckLinks(JsonObject doc, string owner, AppDb db, LimitsOptions o)
    {
        var ids = new List<Guid>();
        foreach (var list in new[] { "people", "events" })
            foreach (var entry in doc[list] as JsonArray ?? [])
            {
                if (entry?["image"] is not JsonValue v || !v.TryGetValue<string>(out var image)) continue;
                if (image.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    return ([], Problem("This timeline still holds pictures inside it; upload them first (the app does this on Save).", StatusCodes.Status400BadRequest));
                if (!image.StartsWith(UrlPrefix)) continue;
                if (!Guid.TryParse(image.AsSpan(UrlPrefix.Length), out var id))
                    return ([], Problem($"\"{image}\" is not a picture link.", StatusCodes.Status400BadRequest));
                ids.Add(id);
            }
        if (ids.Count > o.PortraitsPerTimeline)
            return ([], Problem($"This timeline has {ids.Count} uploaded pictures; at most {o.PortraitsPerTimeline} can be saved.", StatusCodes.Status400BadRequest));
        var distinct = ids.Distinct().ToArray();
        if (distinct.Length > 0 && await db.Images.CountAsync(i => distinct.Contains(i.Id) && i.OwnerId == owner) != distinct.Length)
            return ([], Problem("This timeline links pictures that are not yours or no longer exist.", StatusCodes.Status400BadRequest));
        return (distinct, null);
    }

    // After a save: the linked pictures are in use, so cleanup's grace period starts again from now.
    public static Task MarkSeen(AppDb db, string owner, Guid[] ids, DateTimeOffset now) => ids.Length == 0 ? Task.CompletedTask :
        db.Images.Where(i => ids.Contains(i.Id) && i.OwnerId == owner).ExecuteUpdateAsync(s => s.SetProperty(i => i.SeenAt, now));

    static Task<Guid?> Existing(AppDb db, string owner, byte[] hash) =>
        db.Images.Where(i => i.OwnerId == owner && i.Hash == hash).Select(i => (Guid?)i.Id).FirstOrDefaultAsync();

    // "Linked" = a person's or an event's "image" in one of the owner's timelines is exactly this image's link. Only
    // those fields: an id pasted into a title or note must not keep an upload alive.
    // ponytail: scans the owner's timelines per image; fine at hundreds per user, add an image-to-timeline link
    // table if this gets slow.
    public const string Unlinked = """
        NOT EXISTS (SELECT 1 FROM "Timelines" t WHERE t."OwnerId" = i."OwnerId" AND (
            jsonb_path_exists(t."Data", '$.people[*].image ? (@ == $u)', jsonb_build_object('u', '/api/images/' || i."Id"))
            OR jsonb_path_exists(t."Data", '$.events[*].image ? (@ == $u)', jsonb_build_object('u', '/api/images/' || i."Id"))))
        """;

    // Only images seen within the grace period: older unused ones are about to be deleted anyway, and skipping them
    // keeps this check small however many images an account holds.
    static Task<int> UnusedCount(AppDb db, string owner, TimeSpan grace) =>
        db.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM "Images" i WHERE i."OwnerId" = {0} AND i."SeenAt" > {1} AND """ + Unlinked,
            owner, DateTimeOffset.UtcNow - grace).SingleAsync();

    static string Owner(ClaimsPrincipal me) => me.FindFirstValue(ClaimTypes.NameIdentifier)!;

    static IResult Problem(string detail, int status) => Results.Problem(detail, statusCode: status);
}

// Hourly: deletes images no timeline of their owner links, once unseen for Limits:UnusedGrace (uploads from a Save
// that never finished, portraits removed from every timeline). Deleting a timeline frees its images the same way.
public class ImageCleanup(IServiceScopeFactory scopes, IOptions<LimitsOptions> o, ILogger<ImageCleanup> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDb>();
                var cutoff = DateTimeOffset.UtcNow - o.Value.UnusedGrace;
                var n = await db.Database.ExecuteSqlRawAsync(
                    """DELETE FROM "Images" i WHERE i."SeenAt" < {0} AND """ + Images.Unlinked, [cutoff], stop);
                if (n > 0) log.LogInformation("Deleted {Count} unused images", n);
            }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "Image cleanup failed"); }
        } while (await timer.WaitForNextTickAsync(stop));
    }
}
