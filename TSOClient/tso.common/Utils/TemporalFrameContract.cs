namespace FSO.Common.Utils
{
    /// <summary>
    /// What the temporal resolve declares about one frame before it runs, so TemporalHistoryState can
    /// tell whether the history it keeps still matches:
    ///   1. Layout (Tier + Upscale + ResolveVersion) — which resolve and accumulation regime this frame
    ///      is about to write. TemporalHistoryState compares it against what history was COMMITTED with
    ///      and resets when they're incompatible.
    ///   2. Continuity (FrameId) — do these inputs immediately follow the frame history holds?
    ///      Frames that bypass the resolve (fade/zoom transitions, missing-target fall-throughs)
    ///      advance PPXDepthEngine.FrameId without a Commit, so one-frame motion vectors are never
    ///      applied to older history: the gap clears history instead.
    /// </summary>
    public struct TemporalFrameContract
    {
        public TemporalHistoryState.ResolveTier Tier;
        public bool Upscale;             // the resolve is the upscaler: render-res input, output-res history
        public long FrameId;             // PPXDepthEngine.FrameId these inputs belong to; Commit records
                                         // it, BeginResolve requires history to be exactly one frame older
        public int ResolveVersion;       // VistaResolve.RESOLVE_VERSION; part of the history signature so an
                                         // input/encoding change can never reuse old history
    }
}
