using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Animo.CouchGames.Net
{
    /// <summary>
    /// The session's wire envelope, <c>{ v: 1, epoch, kind, seq, body }</c>. A
    /// port of the web SDK's (packages/couch-sdk src/net/envelope.ts), itself
    /// a port of the Godot SDK's CouchEnvelope, the reference, with the same
    /// rejection taxonomy.
    ///
    /// <c>epoch</c> is the host-minted session generation (0 = unknown, a
    /// guest's first hello only); <c>seq</c> counts per (sender, kind) from 1.
    /// Sender identity is never in the envelope: the transport stamps it. On
    /// the lobby tunnel the body travels as base64 of its JSON, so the header
    /// is validated before the body is decoded.
    /// </summary>
    public sealed class CouchEnvelope
    {
        public const int ProtocolVersion = 1;
        public const long UnknownEpoch = 0;
        /// <summary>2^53-1: every backend round-trips through JSON, so a larger integer would not survive.</summary>
        public const long MaxSafeInt = 9007199254740991;
        /// <summary>The most characters an encoded body may have, checked before decoding.</summary>
        public const int MaxFrameBodyChars = 262144;

        public const string KindHello = "hello";
        public const string KindIntent = "intent";
        public const string KindInput = "input";
        public const string KindSnapshot = "snapshot";
        public const string KindResyncRequest = "resync-request";
        public const string KindResyncResponse = "resync-response";
        public const string KindState = "state";
        public const string KindStateAck = "state-ack";

        public static readonly IReadOnlyList<string> Kinds = new[] { KindHello, KindIntent, KindInput, KindSnapshot, KindResyncRequest, KindResyncResponse, KindState, KindStateAck };
        private static readonly string[] Implemented = { KindHello, KindIntent, KindInput, KindSnapshot, KindState, KindStateAck };
        /// <summary>A gap in these is ignorable: the next supersedes the lost one, or the sender resends.</summary>
        private static readonly string[] GapIgnorable = { KindInput, KindSnapshot, KindState, KindStateAck };

        public CouchEnvelope(string kind, long epoch, long seq, Dictionary<string, object> body, int v = ProtocolVersion)
        {
            V = v;
            Kind = kind;
            Epoch = epoch;
            Seq = seq;
            Body = body ?? new Dictionary<string, object>();
        }

        public int V { get; }
        public long Epoch { get; }
        public string Kind { get; }
        public long Seq { get; }
        public Dictionary<string, object> Body { get; }

        public CouchEnvelope WithEpoch(long epoch) => new CouchEnvelope(Kind, epoch, Seq, Body, V);

        public static CouchEnvelope Make(string kind, long epoch, long seq, Dictionary<string, object> body) => new CouchEnvelope(kind, epoch, seq, body);

        public static bool IsImplemented(string kind) => Array.IndexOf(Implemented, kind) >= 0;
        public static bool IsKind(string kind) => Array.IndexOf((string[])Kinds, kind) >= 0;
        public static bool GapIsIgnorable(string kind) => Array.IndexOf(GapIgnorable, kind) >= 0;

        /// <summary>Frames an envelope for the JSON-only lobby tunnel.</summary>
        public static Dictionary<string, object> ToJsonFrame(CouchEnvelope envelope)
        {
            return new Dictionary<string, object>
            {
                ["v"] = (double)envelope.V,
                ["epoch"] = (double)envelope.Epoch,
                ["kind"] = envelope.Kind ?? "",
                ["seq"] = (double)envelope.Seq,
                ["body"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(CouchJson.Stringify(envelope.Body))),
            };
        }

        private static readonly Regex Base64 = new Regex("^(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$", RegexOptions.CultureInvariant);
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>
        /// Decodes and validates a frame off the lobby tunnel. Rejects, in
        /// order: not-a-dictionary, bad-version, unknown-kind, bad-epoch,
        /// bad-seq, bad-body (not a string), oversized-body, undecodable-body,
        /// bad-body (not an object). Unknown extra keys are ignored.
        /// </summary>
        public static CouchEnvelope FromJsonFrame(object frame, out string error)
        {
            error = "";
            if (!(frame is IDictionary<string, object> f)) return Fail("not-a-dictionary", out error);
            if (!f.TryGetValue("v", out var v) || !CouchJson.IsNumber(v) || CouchJson.Trunc(v) != ProtocolVersion) return Fail("bad-version", out error);
            if (!f.TryGetValue("kind", out var kindValue) || !(kindValue is string kind) || !IsKind(kind)) return Fail("unknown-kind", out error);
            if (!f.TryGetValue("epoch", out var epochValue) || !CouchJson.IsNumber(epochValue)) return Fail("bad-epoch", out error);
            var epochD = Math.Truncate(CouchJson.ToDouble(epochValue));
            if (epochD < 0 || epochD > MaxSafeInt) return Fail("bad-epoch", out error);
            if (!f.TryGetValue("seq", out var seqValue) || !CouchJson.IsNumber(seqValue)) return Fail("bad-seq", out error);
            var seqD = Math.Truncate(CouchJson.ToDouble(seqValue));
            if (seqD < 1 || seqD > MaxSafeInt) return Fail("bad-seq", out error);
            if (!f.TryGetValue("body", out var bodyValue) || !(bodyValue is string encoded)) return Fail("bad-body", out error);
            if (encoded.Length > MaxFrameBodyChars) return Fail("oversized-body", out error);
            string text;
            try
            {
                if (!Base64.IsMatch(encoded)) return Fail("undecodable-body", out error);
                text = StrictUtf8.GetString(Convert.FromBase64String(encoded));
            }
            catch (Exception)
            {
                return Fail("undecodable-body", out error);
            }
            if (!CouchJson.TryParse(text, out var body) || !(body is Dictionary<string, object> map)) return Fail("bad-body", out error);
            return new CouchEnvelope(kind, (long)epochD, (long)seqD, map);
        }

        private static CouchEnvelope Fail(string reason, out string error)
        {
            error = reason;
            return null;
        }
    }

    /// <summary>What <see cref="ReceiveTracker.Observe"/> made of one envelope.</summary>
    public struct Observed
    {
        public bool Accept;
        public bool Reset;
        public bool Duplicate;
        public long Gap;
        public string Reason;
    }

    /// <summary>One per remote sender: its epoch and per-kind sequence counters.</summary>
    public sealed class ReceiveTracker
    {
        private readonly Dictionary<string, long> lastSeq = new Dictionary<string, long>();
        private bool rebased;

        public long Epoch { get; private set; } = CouchEnvelope.UnknownEpoch;

        public void Reset(long epoch)
        {
            Epoch = epoch;
            lastSeq.Clear();
            rebased = false;
        }

        /// <summary>Like Reset, but the first frame of each kind sets its high-water mark with gap 0: the sender may be a new process.</summary>
        public void Rebase(long epoch)
        {
            Epoch = epoch;
            lastSeq.Clear();
            rebased = true;
        }

        /// <summary>
        /// Classifies one envelope. <paramref name="adoptNewEpoch"/> is the
        /// role policy: a guest adopts any epoch different from the tracked
        /// one (resetting every counter); a host rejects a mismatch.
        /// </summary>
        public Observed Observe(CouchEnvelope envelope, bool adoptNewEpoch)
        {
            if (envelope.Epoch != Epoch)
            {
                if (!adoptNewEpoch) return new Observed { Reason = "epoch-mismatch" };
                Reset(envelope.Epoch);
                lastSeq[envelope.Kind] = envelope.Seq;
                return new Observed { Accept = true, Reset = true, Reason = "" };
            }
            if (rebased && !lastSeq.ContainsKey(envelope.Kind))
            {
                lastSeq[envelope.Kind] = envelope.Seq;
                return new Observed { Accept = true, Reason = "" };
            }
            lastSeq.TryGetValue(envelope.Kind, out var last);
            if (envelope.Seq <= last) return new Observed { Duplicate = true, Reason = "duplicate" };
            lastSeq[envelope.Kind] = envelope.Seq;
            return new Observed { Accept = true, Gap = envelope.Seq - last - 1, Reason = "" };
        }
    }
}
