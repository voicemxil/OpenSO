namespace FSO.Common.Utils
{
    /// <summary>
    /// Bookkeeping for the temporal resolve's history: an explicit record of the LAYOUT and FRAME the
    /// history was last written with, so that every way history can become stale is handled in ONE
    /// place, as data. The history itself lives in the resolve (Vista V3's backend textures); a reset
    /// here is reported to it as BeginResolve returning true.
    ///
    /// The lot world and the 3D city view share the resolve while rendering entirely different scenes,
    /// so a presenter switch (DeclareOwner) is one of the reset causes.
    ///
    /// The lifecycle is TRANSACTIONAL:
    ///   BeginResolve(contract) — declares what the resolve is ABOUT to write, verifies it against
    ///     what history was last COMMITTED with (layout signature + frame continuity), and resets
    ///     on any incompatibility. Does NOT mark contents valid.
    ///   Commit(frameId)        — after the resolve actually ran: records the declared layout + frame
    ///     id as the committed state.
    ///   (no Commit)            — a resolve that begins but never commits (not ready, early exit)
    ///     leaves the committed record describing what history genuinely holds; the next frame's
    ///     continuity check (FrameId == committed + 1) then resets, because the scene advanced past
    ///     the history without the resolve seeing it.
    /// </summary>
    public class TemporalHistoryState
    {
        // resolve tiers whose history encodings are mutually incompatible
        public enum ResolveTier : byte
        {
            External = 3, // Vista V3: history lives in the backend's own textures (see External)
        }

        /// <summary>
        /// The resolve keeps its history outside this class (Vista V3's backend textures) and is the
        /// active temporal resolve. Invalidations, presenter switches, layout changes and frame gaps all
        /// make BeginResolve return true, which the resolve turns into its own reset.
        /// </summary>
        public bool External { get; set; }

        // Everything the current history contents were COMMITTED with. Only Commit writes these, so
        // an aborted resolve can't leave them describing history that was never produced.
        private object _Owner;          // which presenter wrote it (lot World instance / city token)
        private ResolveTier _Tier;
        private bool _Upscale;
        private int _Version;           // the resolve's RESOLVE_VERSION at commit
        private long _HistoryFrameId;   // PPXDepthEngine.FrameId of the frame that produced the history
        private bool _HasContents;      // false until the first Commit after a reset

        // the layout declared by the in-flight BeginResolve, promoted to committed by Commit
        private ResolveTier _PendingTier;
        private bool _PendingUpscale;
        private int _PendingVersion;

        private bool _PendingInvalidate;
        public string LastResetReason { get; private set; } = "initial";

        /// <summary>
        /// Bumped on every reset. The jitter drivers (World.PreDraw, city Terrain) restart their
        /// Halton phase index when they observe a new serial, so fresh history always accumulates
        /// from phase 0 and a scale change can't leave the index mid-way through the OLD cycle.
        /// </summary>
        public int ResetSerial { get; private set; }

        /// <summary>
        /// Request a history reset: it happens at the next BeginResolve. Call for any event that makes
        /// reprojection meaningless (camera cut/teleport, world switch) or any state change the layout
        /// signature can't see.
        /// </summary>
        public void Invalidate(string reason)
        {
            if (_PendingInvalidate) return;
            _PendingInvalidate = true;
            LastResetReason = reason;
        }

        /// <summary>
        /// The presenter that will feed the resolve (lot World instance, or the city's static token).
        /// An owner change means the scene content changed wholesale — reprojection would ghost the
        /// previous presenter's image into the new one.
        /// </summary>
        public void DeclareOwner(object owner)
        {
            if (_Owner == owner) return;
            _Owner = owner;
            if (_HasContents) Invalidate("presenter switch (lot/city)");
        }

        /// <summary>
        /// Called by the resolve each frame before it runs, declaring (via the frame contract) the
        /// layout it is about to write and the frame its inputs belong to. Verifies against the
        /// COMMITTED state and performs any pending or mismatch reset. Returns true if history was
        /// reset (the resolve then starts its accumulation over). Contents stay unclaimed until Commit.
        /// (Input-grid changes are not a reset cause: Vista keeps its output-res history across
        /// dynamic-resolution steps and only rebuilds its render-res state.)
        /// </summary>
        public bool BeginResolve(in TemporalFrameContract c)
        {
            if (!External) return false;
            if (_HasContents)
            {
                if (c.Tier != _Tier || c.Upscale != _Upscale)
                    Invalidate($"layout change ({_Tier}{(_Upscale ? "+U" : "")} -> {c.Tier}{(c.Upscale ? "+U" : "")})");
                else if (c.ResolveVersion != _Version)
                    Invalidate($"resolve version ({_Version} -> {c.ResolveVersion})");
                else if (c.FrameId != _HistoryFrameId + 1)
                    // frames were presented without a committed resolve (fade/zoom transition,
                    // fall-through, aborted draw): one-frame motion can't reproject across the gap
                    Invalidate($"frame gap (history frame {_HistoryFrameId} -> current {c.FrameId})");
            }
            _PendingTier = c.Tier;
            _PendingUpscale = c.Upscale;
            _PendingVersion = c.ResolveVersion;
            bool reset = _PendingInvalidate;
            if (reset) Clear();
            return reset;
        }

        /// <summary>
        /// Called by the resolve AFTER it ran: promotes the declared layout to the committed record,
        /// stamps the frame id and marks contents valid. Every path that skips this leaves the
        /// committed state untouched — the frame-gap check in BeginResolve then handles the miss.
        /// </summary>
        public void Commit(long frameId)
        {
            _Tier = _PendingTier;
            _Upscale = _PendingUpscale;
            _Version = _PendingVersion;
            _HistoryFrameId = frameId;
            _HasContents = true;
        }

        /// <summary>
        /// Forget the committed record without resetting: the next BeginResolve skips its layout and
        /// continuity checks (pending invalidations still apply), so Vista keeps its history across the
        /// re-apply. World.ChangeAAMode / ConfigureCityAA call this on every AA config re-apply, at the
        /// point where the removed ping-pong history allocation used to do the same as a side effect
        /// (EnableHistoryTargets(false) under Vista), so Vista behaves exactly as before.
        /// </summary>
        public void ForgetCommitted()
        {
            _HasContents = false;
        }

        private void Clear()
        {
            _PendingInvalidate = false;
            _HasContents = false;
            ResetSerial++;
            System.Diagnostics.Debug.WriteLine($"[TAA] history reset: {LastResetReason}");
        }
    }
}
