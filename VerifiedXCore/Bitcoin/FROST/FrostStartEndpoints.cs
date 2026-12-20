using System.Runtime.CompilerServices;
using VerifiedXCore.Bitcoin.FROST.Models;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// The endpoints a held key ceremony's start arrived from. A start whose content its leader did not sign (a web wallet's
    /// attempt its owner signed alone) has its Round 2 set taken only from the endpoint it was started from, since nothing
    /// else says the set is the coordinator's. Anyone who received the start can send a copy of it, and a copy that arrived
    /// first named its sender that endpoint: the coordinator's own start was then taken as a copy, and its Round 2 set was
    /// refused at this validator for good.
    /// <list type="bullet">
    /// <item>Until this validator makes its Round 2 for the ceremony, every endpoint that delivered the same start (up to
    /// <see cref="MaxCandidates"/>) may post its Round 2 set, and a large body without its leader's headers.</item>
    /// <item>The endpoint whose set this validator makes its Round 2 from becomes the ceremony's endpoint, and the others are
    /// forgotten: what follows (the share batch) comes from it alone, as before.</item>
    /// </list>
    /// A copier can still post a set of its own before the coordinator does, as one that arrived first could before; it no
    /// longer keeps the coordinator out by sending a copy of the start alone. Node-local.
    /// </summary>
    public static class FrostStartEndpoints
    {
        /// <summary>Endpoints kept for one ceremony besides the one its first start came from; later ones are not kept.</summary>
        public const int MaxCandidates = 64;

        private static readonly ConditionalWeakTable<DKGSession, HashSet<string>> Candidates = new();

        /// <summary>Notes that the ceremony's start arrived again from <paramref name="endpoint"/>, while its Round 2 is not made here.</summary>
        public static void Note(DKGSession session, string? endpoint)
        {
            if (string.IsNullOrEmpty(endpoint) || Round2Made(session) || FrostSigningAuthorization.SameLeaderEndpoint(session.StartRemoteIp, endpoint)) return;
            var set = Candidates.GetOrCreateValue(session);
            lock (set) if (set.Count < MaxCandidates) set.Add(endpoint);
        }

        /// <summary>Whether <paramref name="endpoint"/> may post the ceremony's Round 2 set (and a large body without headers) as its start's endpoint.</summary>
        public static bool MayPost(DKGSession session, string? endpoint)
        {
            if (FrostSigningAuthorization.SameLeaderEndpoint(session.StartRemoteIp, endpoint)) return true;
            if (string.IsNullOrEmpty(endpoint) || Round2Made(session) || !Candidates.TryGetValue(session, out var set)) return false;
            lock (set) return set.Contains(endpoint);
        }

        /// <summary>The ceremony's Round 2 was made here from <paramref name="endpoint"/>'s set: it is the ceremony's endpoint from now on.</summary>
        public static void Bind(DKGSession session, string? endpoint)
        {
            if (string.IsNullOrEmpty(endpoint)) return;
            if (!FrostSigningAuthorization.SameLeaderEndpoint(session.StartRemoteIp, endpoint)) session.StartRemoteIp = endpoint;
            Candidates.Remove(session);
        }

        private static bool Round2Made(DKGSession session) => !string.IsNullOrEmpty(session.Round2Secret);
    }
}
