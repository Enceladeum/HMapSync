using System;
using System.Numerics;

namespace HMSync.Services;

/// <summary>
/// An outgoing line of /say, /yell, /shout or /em carries the speaker's position and heading, like the heartbeat does. On an
/// HMS map that is a spot on the virtual map, so the real position from the start of the session is written over it before
/// the line leaves.
///
/// Fail closed: a line that is not certain to have the known layout is held back, never sent as it is. Certain means the
/// payload size, the speaker id and the kind of chat are the expected ones, and that at least one line since the plugin
/// loaded had exactly the player's live position and heading in the four fields.
///
/// Layout from the send buffer (read from the 2026.11.25 client): +0x08 payload size (0x430), +0x20 always 0, +0x24 entity
/// id of the speaker, +0x28 X, +0x2C Y, +0x30 Z, +0x34 heading (radians), +0x38 kind of chat (u16), +0x3A text.
/// </summary>
internal sealed unsafe class ChatPositionPin
{
    public enum Result { Pinned, NotChat, OtherKind, NotCertain }

    private const int SizeAt = 0x08, ZeroAt = 0x20, SpeakerAt = 0x24, PlaceAt = 0x28, HeadingAt = 0x34, KindAt = 0x38;
    private const int KnownSize = 0x430;

    // The first line has to match this closely on each axis (yalms) and in heading (radians).
    private const float ProofApart = 0.5f, ProofTurned = 0.1f, ProofSpread = 0.1f;
    // Once proven, the layout cannot move while the game runs. A larger gap is then only speed between two frames.
    private const float ProvenApart = 10f;

    private sealed record Player(uint Entity, Vector3 Pos, float Heading);

    private volatile Player? player;   // written by the frame thread, read by the thread that sends
    private bool proven;               // only the thread that sends

    public void SetPlayer(uint entity, Vector3 pos, float heading) => player = new Player(entity, pos, heading);

    public void ClearPlayer() => player = null;

    /// <summary>Writes home into the packet, or leaves it untouched and says why it must not leave.</summary>
    /// <param name="home">Null if no position was captured at the start of the session.</param>
    /// <param name="why">For the log; empty when pinned. Holds no position and no text.</param>
    public Result Pin(nint pkt, Vector3? home, float homeHeading, out string why)
    {
        why = string.Empty;
        int size = *(int*)(pkt + SizeAt);
        if (size != KnownSize)
        {
            why = $"payload size 0x{size:X}, expected 0x{KnownSize:X}";
            return Result.NotChat;
        }

        var now = player;
        if (now == null) { why = "the character's position is not known yet"; return Result.NotCertain; }
        if (home == null) { why = "no start position was captured"; return Result.NotCertain; }
        if (*(uint*)(pkt + ZeroAt) != 0) { why = "the field before the speaker id is not 0"; return Result.NotCertain; }
        if (*(uint*)(pkt + SpeakerAt) != now.Entity) { why = "the speaker id is not the player's"; return Result.NotCertain; }

        ushort kind = *(ushort*)(pkt + KindAt);
        if (!IsSpatial(kind)) { why = $"chat kind {kind} is not say, yell, shout or emote"; return Result.OtherKind; }

        var place = (float*)(pkt + PlaceAt);
        var sent = new Vector3(place[0], place[1], place[2]);
        float heading = *(float*)(pkt + HeadingAt);
        // Written so that a NaN fails every comparison.
        if (!(Vector3.Distance(sent, now.Pos) <= ProvenApart)) { why = "the position in it is not the character's"; return Result.NotCertain; }
        if (!(MathF.Abs(heading) <= MathF.Tau)) { why = "the heading in it is not an angle"; return Result.NotCertain; }
        if (!proven && !(proven = Proves(sent, heading, now)))
        {
            why = "position and heading do not match the character closely enough to prove the layout";
            return Result.NotCertain;
        }

        var h = home.Value;
        place[0] = h.X;
        place[1] = h.Y;
        place[2] = h.Z;
        *(float*)(pkt + HeadingAt) = homeHeading;
        return Result.Pinned;
    }

    private static bool IsSpatial(ushort kind) => kind is 10 or 11 or 28 or 30;   // say, shout, custom emote, yell

    // Matching values prove the layout only if shifted fields could not match too: the three coordinates have to differ from
    // each other, and the heading must not be about 0, or empty memory would pass as a player at the origin.
    private static bool Proves(Vector3 sent, float heading, Player now)
    {
        var d = Vector3.Abs(sent - now.Pos);
        float apart = MathF.Max(d.X, MathF.Max(d.Y, d.Z));
        float turned = MathF.Abs(MathF.IEEERemainder(heading - now.Heading, MathF.Tau));
        if (!(apart <= ProofApart) || !(turned <= ProofTurned)) return false;
        float most = MathF.Max(now.Pos.X, MathF.Max(now.Pos.Y, now.Pos.Z));
        float least = MathF.Min(now.Pos.X, MathF.Min(now.Pos.Y, now.Pos.Z));
        return most - least > 3 * apart + ProofSpread && MathF.Abs(now.Heading) > 3 * turned;
    }
}
