/* GlyphLod.cs
 *
 * Chooses the glyph level of detail (LOD) to keep the glyphs' triangles
 * within what the GPU can draw.
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR;

namespace IVLab.ABREngine
{
    /// <summary>
    /// Glyph level of detail for every glyph impression together.
    ///
    /// Each frame's glyph triangles (glyphs drawn, after Glyph Density, times
    /// the faces of their mesh) are kept within a budget: the finest LOD whose
    /// total fits is used, coarsening every impression alike. An impression's
    /// own <see cref="SimpleGlyphDataImpression.glyphLod"/> is the finest it
    /// gets. The budget comes from <see cref="ABRConfig.glyphTriangleBudget"/>
    /// (default: a headset-sized budget on mobile platforms, no limit
    /// elsewhere). With <see cref="ABRConfig.glyphLodFollowsFrameTime"/> it is
    /// lowered while frames take longer than the display allows, and raised
    /// back after a while at full frame rate, so the triangles that other
    /// impressions, passthrough and so on cost are accounted for too.
    /// </summary>
    public static class GlyphLod
    {
        /// <summary>Budget on mobile platforms (Quest) when the config sets none.</summary>
        public const long DefaultMobileBudget = 1_200_000;
        private const long MinBudget = 50_000;

        /// <summary>LOD every glyph impression is coarsened to (0: none).</summary>
        public static int Level { get; private set; }

        /// <summary>Current triangle budget (0: no limit).</summary>
        public static long Budget { get; private set; }

        /// <summary>Glyph triangles at the current level, as last computed.</summary>
        public static long Triangles { get; private set; }

        /// <summary>
        /// Factor on every glyph impression's Glyph Density (1: as styled).
        /// Below 1 only when the coarsest LOD is over the budget.
        /// </summary>
        public static float DensityScale { get; private set; } = 1f;
        private const float MinDensityScale = 0.05f;
        private static float thickerSince = -1f;   // when a higher scale first fitted

        private static long baseBudget = -1;
        private static float nextChoice;

        // Frame time, averaged over windows of about a second.
        private static float windowStart = -1f;
        private static int windowFrames;
        private static double windowMs;
        private static float coolUntil;        // no budget change before this
        private static float fullRateSince = -1f;
        private static float lastRaise = -100f;
        private static float noRaiseUntil;     // a raise that missed frames holds the budget
        private static double windowMaxMs;     // longest frame in the window
        private static float measureFrom;      // frame time is ignored before this (startup, restyles)
        private static double lastAverageMs;

        // Going to a finer level waits until it has fitted for a while.
        private static int finerLevel = -1;
        private static float finerSince;
        private static float nextSummary;

        /// <summary>The LOD an impression draws with.</summary>
        public static int LodFor(SimpleGlyphDataImpression impression) =>
            Math.Max(impression.glyphLod, Level);

        /// <summary>Called by the engine every frame.</summary>
        public static void Update(ABREngine engine)
        {
            ABRConfig config = engine.Config;
            if (config == null)
                return;
            float now = Time.unscaledTime;

            long b = config.glyphTriangleBudget > 0 ? config.glyphTriangleBudget
                   : config.glyphTriangleBudget < 0 ? 0
                   : Application.isMobilePlatform ? DefaultMobileBudget : 0;
            if (b != baseBudget)
            {
                baseBudget = b;
                Budget = b;
                nextChoice = 0f;
                measureFrom = now + 3f;      // loading the state stalls the first frames
                windowStart = -1f;
                if (b > 0)
                    Debug.Log($"[ABR GlyphLod] glyph triangle budget {Count(b)}" +
                              (config.glyphLodFollowsFrameTime ? ", following frame time" : ""));
            }
            if (baseBudget <= 0)
            {
                if (Level != 0)
                    Apply(engine, 0, engine.GetDataImpressions<SimpleGlyphDataImpression>());
                if (DensityScale != 1f)
                    Thin(engine, 1f, engine.GetDataImpressions<SimpleGlyphDataImpression>());
                return;
            }

            if (config.glyphLodFollowsFrameTime)
                FollowFrameTime(now);
            if (now < nextChoice)
                return;
            nextChoice = now + 0.5f;
            try
            {
                Choose(engine, now);
                if (now >= nextSummary)
                {
                    nextSummary = now + 10f;
                    var glyphs = engine.GetDataImpressions<SimpleGlyphDataImpression>();
                    if (glyphs != null && glyphs.Count > 0)
                        Debug.Log($"[ABR GlyphLod] {Count(Triangles)} glyph triangles at LOD {Lods(glyphs)}" +
                                  (DensityScale < 1f ? $", density x{DensityScale:0.##}" : "") + $", budget {Count(Budget)}" +
                                  (lastAverageMs > 0 ? $", frames {lastAverageMs:F1} ms" : ""));
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ABR GlyphLod] {e.Message}");
            }
        }

        private static void Choose(ABREngine engine, float now)
        {
            List<SimpleGlyphDataImpression> glyphs = engine.GetDataImpressions<SimpleGlyphDataImpression>();
            if (glyphs == null || glyphs.Count == 0)
                return;
            int coarsest = 0;
            foreach (var gi in glyphs)
                coarsest = Math.Max(coarsest, gi.LodCount - 1);
            var totals = new long[coarsest + 1];
            for (int l = 0; l <= coarsest; l++)
                foreach (var gi in glyphs)
                    totals[l] += gi.TrianglesAt(Math.Max(gi.glyphLod, l));

            // The finest level within the budget, else the coarsest.
            int level = coarsest;
            for (int l = 0; l <= coarsest; l++)
            {
                if (totals[l] <= Budget)
                {
                    level = l;
                    break;
                }
            }
            // Coarser at once; finer only after it has fitted for 3 s, so a
            // glyph count that wobbles over time steps doesn't flip the level.
            if (level < Level)
            {
                if (finerLevel != level)
                {
                    finerLevel = level;
                    finerSince = now;
                }
                if (now - finerSince < 3f)
                {
                    Triangles = (long)(totals[Math.Min(Level, coarsest)] * DensityScale);
                    return;
                }
            }
            finerLevel = -1;
            if (level != Level)
                Apply(engine, level, glyphs);

            // Even the coarsest LOD over the budget: thin the glyphs to fit.
            // Thinner at once; thicker only after it has fitted for 3 s, and
            // only for a change of more than 10%, so the glyph count
            // wobbling over time steps doesn't resample them again and again.
            float scale = totals[level] > Budget && totals[level] > 0
                ? Mathf.Clamp((float)Budget / totals[level], MinDensityScale, 1f)
                : 1f;
            if (scale < DensityScale * 0.95f)
            {
                thickerSince = -1f;
                Thin(engine, scale, glyphs);
            }
            else if (scale > DensityScale * 1.1f || (scale == 1f && DensityScale < 1f))
            {
                if (thickerSince < 0f)
                    thickerSince = now;
                else if (now - thickerSince >= 3f)
                {
                    thickerSince = -1f;
                    Thin(engine, scale, glyphs);
                }
            }
            else
            {
                thickerSince = -1f;
            }
            Triangles = (long)(totals[level] * DensityScale);
        }

        private static void Thin(ABREngine engine, float scale, List<SimpleGlyphDataImpression> glyphs)
        {
            float was = DensityScale;
            DensityScale = scale;
            if (glyphs == null || glyphs.Count == 0)
                return;
            foreach (var gi in glyphs)
                gi.RenderHints.StyleChanged = true;
            Debug.Log($"[ABR GlyphLod] glyph density x{was:0.##} -> x{scale:0.##} of the style's" +
                      (Budget > 0 ? $", budget {Count(Budget)}" : ""));
            measureFrom = Time.unscaledTime + 2f;
            engine.Render();
        }

        private static void Apply(ABREngine engine, int level, List<SimpleGlyphDataImpression> glyphs)
        {
            glyphs = glyphs ?? new List<SimpleGlyphDataImpression>();
            string was = Lods(glyphs);
            int previous = Level;
            Level = level;
            bool changed = false;
            foreach (var gi in glyphs)
            {
                if (Math.Max(gi.glyphLod, previous) != Math.Max(gi.glyphLod, level))
                {
                    gi.RenderHints.StyleChanged = true;
                    changed = true;
                }
            }
            if (!changed)
                return;
            Debug.Log($"[ABR GlyphLod] glyphs from LOD {was} to {Lods(glyphs)}: {Count(Triangles)} triangles" +
                      (Budget > 0 ? $", budget {Count(Budget)}" : ""));
            measureFrom = Time.unscaledTime + 2f;   // restyling stalls a frame or two
            engine.Render();
        }

        // The LODs glyph impressions draw with ("1", or "1/2" when they differ),
        // counting from 0, the finest.
        private static string Lods(List<SimpleGlyphDataImpression> glyphs)
        {
            var seen = new SortedSet<int>();
            foreach (var gi in glyphs)
                seen.Add(Math.Min(LodFor(gi), Math.Max(0, gi.LodCount - 1)));
            return seen.Count == 0 ? "-" : string.Join("/", seen);
        }

        private static void FollowFrameTime(float now)
        {
            if (windowStart < 0f)
                windowStart = now;
            double frameMs = Time.unscaledDeltaTime * 1000.0;
            windowMs += frameMs;
            windowMaxMs = Math.Max(windowMaxMs, frameMs);
            windowFrames++;
            if (now - windowStart < 1f)
                return;
            double average = windowMs / windowFrames;
            double longest = windowMaxMs;
            windowStart = now;
            windowMs = 0;
            windowMaxMs = 0;
            windowFrames = 0;
            lastAverageMs = average;

            // A headset presents at its display's rate; a frame that runs
            // over waits for the next refresh, so missed frames show up as
            // a longer average interval.
            double interval = 1000.0 / RefreshRate();
            // Loading a state, restyling or a data batch stalls single frames;
            // those say nothing about what the glyphs cost.
            if (now < measureFrom || longest > Math.Max(250.0, interval * 10.0))
                return;
            if (average > interval * 1.15)
            {
                fullRateSince = -1f;
                if (now < coolUntil || Budget <= MinBudget)
                    return;
                if (now - lastRaise < 10f)
                    noRaiseUntil = now + 60f;   // that raise was too much
                Budget = Math.Max(MinBudget, Budget * 7 / 10);
                coolUntil = now + 3f;
                nextChoice = 0f;
                Debug.Log($"[ABR GlyphLod] frames take {average:F1} ms (display {interval:F1} ms): budget down to {Count(Budget)}");
            }
            else if (average < interval * 1.05)
            {
                if (fullRateSince < 0f)
                    fullRateSince = now;
                if (Budget >= baseBudget || now < coolUntil || now < noRaiseUntil || now - fullRateSince < 5f)
                    return;
                Budget = Math.Min(baseBudget, Budget * 5 / 4);
                lastRaise = now;
                fullRateSince = now;
                coolUntil = now + 3f;
                nextChoice = 0f;
                Debug.Log($"[ABR GlyphLod] full frame rate: budget up to {Count(Budget)}");
            }
            else
            {
                fullRateSince = -1f;
            }
        }

        private static readonly List<XRDisplaySubsystem> displays = new List<XRDisplaySubsystem>();

        private static float RefreshRate()
        {
            SubsystemManager.GetSubsystems(displays);
            foreach (var d in displays)
            {
                if (d.running && d.TryGetDisplayRefreshRate(out float hz) && hz > 1f)
                    return hz;
            }
            double screen = Screen.currentResolution.refreshRateRatio.value;
            return screen > 1.0 ? (float)screen : 60f;
        }

        private static string Count(long triangles) => $"{triangles:N0}";
    }
}
