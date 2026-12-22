using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

public record TimelineInfo(Guid Id, string Title, bool Pinned, int Size, DateTimeOffset UpdatedAt);
// Either or both: a new title, pinned or not.
public record TimelinePatch(string? Title, bool? Pinned);

// The signed-in user's timelines. Every query is filtered by owner, so another user's id answers 404.
public static class Timelines
{
    public static void MapTimelines(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/timelines").RequireAuthorization();

        g.MapGet("/", async (ClaimsPrincipal me, AppDb db) =>
            await db.Timelines.Where(t => t.OwnerId == Owner(me)).OrderByDescending(t => t.CreatedAt)
                .Select(t => new TimelineInfo(t.Id, t.Title, t.Pinned, t.Size, t.UpdatedAt)).ToListAsync());

        g.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal me, AppDb db) =>
            await db.Timelines.Where(t => t.Id == id && t.OwnerId == Owner(me)).Select(t => t.Data).FirstOrDefaultAsync()
                is { } data ? Results.Text(data, "application/json") : Results.NotFound());

        // The list is newest first. At most Limits:TimelinesPerUser per account; saving over one (PUT) is never refused.
        // ponytail: count, then insert, not atomic: up to SaveBurst POSTs sent at once can all pass (a few over the cap).
        // Lock per user in the same transaction if that ever matters.
        g.MapPost("/", async (HttpRequest req, ClaimsPrincipal me, AppDb db, IOptions<LimitsOptions> o) =>
        {
            if (await db.Timelines.CountAsync(t => t.OwnerId == Owner(me)) >= o.Value.TimelinesPerUser)
                return Results.Problem(
                    $"You have {o.Value.TimelinesPerUser} saved timelines, the most an account can keep. Delete one in My timelines, or export this one as a file.",
                    statusCode: StatusCodes.Status409Conflict);
            var (json, title, images, problem) = await Read(req, Owner(me), db, o.Value);
            if (problem is not null) return problem;
            var now = DateTimeOffset.UtcNow;
            var t = new Timeline { Id = Guid.NewGuid(), OwnerId = Owner(me), CreatedAt = now };
            Store(t, json, title, now);
            db.Timelines.Add(t);
            await db.SaveChangesAsync();
            await Images.MarkSeen(db, Owner(me), images, now);
            return Results.Ok(Info(t));
        }).RequireRateLimiting("save");

        // ponytail: last write wins; add a version check if two tabs overwriting each other becomes a problem.
        g.MapPut("/{id:guid}", async (Guid id, HttpRequest req, ClaimsPrincipal me, AppDb db, IOptions<LimitsOptions> o) =>
        {
            var (json, title, images, problem) = await Read(req, Owner(me), db, o.Value);
            if (problem is not null) return problem;
            var t = await db.Timelines.FirstOrDefaultAsync(t => t.Id == id && t.OwnerId == Owner(me));
            if (t is null) return Results.NotFound();
            var now = DateTimeOffset.UtcNow;
            Store(t, json, title, now);
            await db.SaveChangesAsync();
            await Images.MarkSeen(db, Owner(me), images, now);
            return Results.Ok(Info(t));
        }).RequireRateLimiting("save");

        // From the list. A rename changes the title inside the JSON too, so the list, the app and exports agree.
        // Pinning is not an edit: the saved time stays.
        g.MapPatch("/{id:guid}", async (Guid id, TimelinePatch req, ClaimsPrincipal me, AppDb db) =>
        {
            var t = await db.Timelines.FirstOrDefaultAsync(t => t.Id == id && t.OwnerId == Owner(me));
            if (t is null) return Results.NotFound();
            if (req.Title is not null)
            {
                var title = TitleOf(req.Title);
                var doc = JsonNode.Parse(t.Data)!.AsObject();
                doc["title"] = title;
                Store(t, doc.ToJsonString(), title, DateTimeOffset.UtcNow);
            }
            if (req.Pinned is { } pinned) t.Pinned = pinned;
            await db.SaveChangesAsync();
            return Results.Ok(Info(t));
        });

        g.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal me, AppDb db) =>
            await db.Timelines.Where(t => t.Id == id && t.OwnerId == Owner(me)).ExecuteDeleteAsync() > 0
                ? Results.NoContent() : Results.NotFound());
    }

    static TimelineInfo Info(Timeline t) => new(t.Id, t.Title, t.Pinned, t.Size, t.UpdatedAt);

    static string Owner(ClaimsPrincipal me) => me.FindFirstValue(ClaimTypes.NameIdentifier)!;

    static string TitleOf(string? title) => string.IsNullOrWhiteSpace(title) ? "Untitled timeline" : title.Trim();

    static void Store(Timeline t, string json, string title, DateTimeOffset now)
    {
        t.Data = json;
        t.Title = title;
        t.Size = Encoding.UTF8.GetByteCount(json);
        t.UpdatedAt = now;
    }

    // The body is the timeline as the app exports it, with every picture already uploaded (/api/images/{id}).
    // Its shape and pictures are checked here; the app's loader checks the rest. Returns the picture ids it links.
    static async Task<(string Json, string Title, Guid[] Images, IResult? Problem)> Read(HttpRequest req, string owner, AppDb db, LimitsOptions o)
    {
        req.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = o.TimelineTextBytes;
        string json;
        try { json = await new StreamReader(req.Body, Encoding.UTF8).ReadToEndAsync(); }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Fail(Results.Problem(
                $"This timeline's text is over {o.TimelineTextBytes / 1_000_000.0:0.#} MB, too big to save. Export it as a file instead.",
                statusCode: StatusCodes.Status413PayloadTooLarge));
        }
        JsonObject? doc = null;
        try { doc = JsonNode.Parse(json) as JsonObject; }
        catch (System.Text.Json.JsonException) { }
        if (doc?["events"] is not JsonArray)
            return Fail(Results.Problem("This is not a timeline.", statusCode: StatusCodes.Status400BadRequest));

        var (images, problem) = await Images.CheckLinks(doc, owner, db, o);
        if (problem is not null) return Fail(problem);
        var title = doc["title"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return (json, TitleOf(title), images, null);
    }

    static (string, string, Guid[], IResult?) Fail(IResult problem) => ("", "", [], problem);
}
