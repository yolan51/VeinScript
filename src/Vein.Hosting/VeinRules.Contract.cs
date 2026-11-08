using System.Text.Json;

namespace Vein.Hosting;

// The JSON a rules request and its answer travel as (VeinRules.Ask). Property names travel camelCase. It is the
// contract of VeinWagon's `POST /v1/ask` (VeinWagon docs/API.md), which a VeinScript service passes through.

/// What a game asks: which kits, the things involved, what it wants to happen, and how long to let it run.
internal sealed class AskRequest
{
    /// Kit names, as VeinRules.Describe lists them: `farm`, `fight`. The kits the caller adds (`also`) come too.
    public List<string> Kits { get; init; } = new();

    /// Starts `random()`, `chance` and `pick` over: the same request gives the same answer.
    public int Seed { get; init; }

    /// Frames to run BEFORE the asks, so placed roles settle first (a fight role is armed on its first frame);
    /// what they change is in the answer too.
    public int Warm { get; init; }

    /// Frames to run after the asks, and the seconds each frame lasts.
    public int Ticks { get; init; } = 1;
    public double Step { get; init; } = 1.0 / 60;

    /// Setting key (`genesis.Core.Clock.dayLength`) → value, for this request only.
    public Dictionary<string, JsonElement> Settings { get; init; } = new();

    public List<ThingIn> Things { get; init; } = new();
    public List<AskIn> Asks { get; init; } = new();

    /// The events to send back (`["Ripened", "Sold"]`); empty sends them all. Refusals always come back.
    public List<string> Hear { get; init; } = new();

    /// Also send every thing as it now stands (`things` in the answer): for a game that keeps no rules of its own.
    public bool Full { get; init; }
}

/// One thing of the game's world. Either a `role` (a kit's builder, brought as `bring` would, its `fields` by name
/// and `at` its place) or raw `shapes`; either way with `marks`. A field that names another thing holds its id.
internal sealed class ThingIn
{
    public string Id { get; init; } = "";
    public string? Role { get; init; }
    public Dictionary<string, JsonElement> Fields { get; init; } = new();
    public double[]? At { get; init; }
    public Dictionary<string, Dictionary<string, JsonElement>> Shapes { get; init; } = new();
    public List<string> Marks { get; init; } = new();
}

/// One thing the game wants to happen: an event the kits hear (`Used`), or a player's action
/// (`ActionPressed` / `ActionReleased` with `action`, and optionally `strength` and `player`).
internal sealed class AskIn
{
    public string Event { get; init; } = "";
    public Dictionary<string, JsonElement> Fields { get; init; } = new();
}

/// What happened: the changes to the game's things (and the things the rules made), every event the rules sent,
/// and the refusals among them (`@Refused`: what could not happen, and why).
///
/// A change is `{ "op": …, "id": …, … }` with only the members its op uses: spawn (shapes, marks), destroy,
/// attach (shape, fields), detach (shape), set (shape, field, value), mark and unmark (mark). It is a dictionary,
/// not a record, so that a `set` to no thing says `"value": null` while a `mark` says nothing of values.
internal sealed record AskAnswer(List<Dictionary<string, object?>> Changes, List<Heard> Events, List<Heard> Refused)
{
    /// With `full`: every thing as it now stands (the request's, then what the rules made).
    public List<ThingOut>? Things { get; init; }
}

/// A thing as it stands: send it back as it is next time (`shapes` and `marks`, under the same `id`).
internal sealed record ThingOut(string Id, SortedDictionary<string, SortedDictionary<string, object?>> Shapes, List<string> Marks);

internal sealed record Heard(string Event, SortedDictionary<string, object?> Fields);

/// A request the rules cannot run: 400, with what to fix.
internal sealed class RulesError(string message, object? detail = null) : Exception(message)
{
    public object? Detail { get; } = detail;
}
