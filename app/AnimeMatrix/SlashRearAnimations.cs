using GHelper.USB;
using System.Drawing;

namespace GHelper.AnimeMatrix
{
    // Host-rendered interpretations of AniMatrix Slash animations
    // for the LampArray rear backend (SlashDeviceRear).
    //
    // On real AniMatrix hardware Bounce, Loading, Flow, Spectrum,
    // Hazard and Ramp are animations computed by the controller's
    // firmware from a mode-code byte; the app carries no frame data
    // for them, so on the Z13's rear bar they used to be greyed out
    // (PR #36) with a static frame substituted behind the greying.
    // The LampArray face, though, takes per-lamp frames — so these
    // six can be rendered on the host instead. Each pattern below
    // is an original interpretation of the named effect, designed
    // for an 11-lamp diagonal strip from the name and the ROG
    // Slash's visual identity. They are NOT the AniMatrix firmware
    // effects, and nothing here is ever sent to an AniMatrix
    // controller: this player exists only inside the rear backend.
    //
    // The remaining firmware modes stay unimplemented, honestly:
    // Slash, BitStream, Transmission, Flux, Phantom and
    // Interfacing have no visual identity separable on this strip
    // from the six above (or none the name supports at all), FX1-3
    // are unnamed slots, and Start / Buzzer are event one-shots
    // with no published reference. They remain greyed in the
    // combo on this backend (the support predicate lives in
    // SlashDeviceRear.RunsOnRearBackend).
    //
    // Vendor reproductions (2026-12-18): Flow, Hazard and
    // GameOver are no longer interpretations. ASUS publishes
    // preview GIFs for exactly these three Slash patterns (its
    // Slash Lighting FAQ), and the tables below are those GIFs
    // measured frame by frame at the vendor strip's 7-segment
    // resolution (segment coverage, quantised), resampled onto
    // the 11 lamps by nearest segment centre. The GIFs are
    // preview renders, not hardware captures; the claim is
    // fidelity to the preview. GameOver is a firmware one-shot
    // played here as a loop of its preview cycle (1.69 s),
    // because as a running-mode combo entry a loop is the only
    // honest shape the existing player offers. The three vendor
    // patterns carry NO non-zero floor: their dark frames and
    // dark pauses are part of the measured sequence, so the
    // floor rule below applies only to the four remaining
    // interpretations (Bounce, Loading, Spectrum, Ramp), and
    // the player's all-black guard exempts the vendor modes.
    //
    // Player mechanics mirror the rear Synthwave driver in
    // Aura.cs: a 50 ms System.Timers.Timer, a lock, frames built
    // per tick and handed to RearLampArray.SetLamps — so the
    // LampArray driver's recovery hardening (PR #35), per-lamp
    // change batching and skip-unchanged writes all apply, and a
    // frame identical to the last costs zero writes. Patterns are
    // computed in travel coordinates — u = 0 is the lamp a sweep
    // visits first, the bottom of the slash as seen from behind
    // (RearLampArray.UpOrder) — and placed into frame order
    // through that array.
    //
    // Colour: the motion patterns are intensity patterns rendered
    // through the tint the other software modes use (the user's
    // configured rear colour, white when unset — the arithmetic
    // of RearLampArray.BuildTintedFrame), taken through the
    // backend's effective tint, under which an exactly-black
    // stored colour also counts as unset (SlashDeviceRear.
    // EffectiveTint). Spectrum is inherently chromatic and
    // renders in full colour. The interpretation patterns carry
    // a non-zero floor, so no interpretation frame is ever
    // all-black; the vendor reproductions' measured dark phases
    // are the one exception (see above).
    //
    // Brightness: the Slash brightness level (Dim / Medium /
    // Bright) scales every frame on the way out as level / 3 —
    // the one scale every host-rendered mode on this backend now
    // renders at (see SlashDeviceRear). The power policy's
    // battery-dim factor (SlashRearPower) composes on top of it
    // while the machine is on battery, and the policy's
    // suspension (backlight timeout / off on battery) stops the
    // player outright — a suspended player emits nothing.
    //
    // Pace: the Slash form's interval setting, a device-side
    // parameter on AniMatrix hardware, is honoured here as a pace
    // control: interval 0 keeps the designed pace, interval s in
    // [1, 5] scales the phase advance by 2 / s — a larger interval
    // is a slower animation, the firmware parameter's direction.
    public static class SlashRearAnimations
    {
        const int TickMs = 50;

        static readonly HashSet<SlashMode> animations = new()
        {
            SlashMode.Bounce, SlashMode.Loading, SlashMode.Flow,
            SlashMode.Spectrum, SlashMode.Hazard, SlashMode.Ramp,
            SlashMode.GameOver,
        };

        public static bool IsAnimation(SlashMode mode) => animations.Contains(mode);

        // The vendor-reproduction modes: their frames come from
        // the measured preview-GIF tables below, not from a
        // formula, and their dark phases are intentional.
        public static bool IsVendorReproduction(SlashMode mode) =>
            mode is SlashMode.Flow or SlashMode.Hazard or SlashMode.GameOver;

        static readonly double[][] VendorFlow =
        {
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 1.00, 0.00, 0.00, 0.00, 0.00, 0.00, 1.00 },
            new double[] { 1.00, 0.00, 0.00, 0.00, 0.00, 0.00, 1.00 },
            new double[] { 0.00, 1.00, 1.00, 0.00, 1.00, 1.00, 0.00 },
            new double[] { 0.00, 0.00, 1.00, 1.00, 1.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 1.00, 1.00, 1.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.45, 1.00, 1.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.45, 1.00, 1.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.45, 1.00, 1.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 1.00, 1.00, 1.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 1.00, 1.00, 1.00, 0.00, 0.00 },
            new double[] { 0.00, 1.00, 0.45, 0.00, 0.45, 1.00, 0.00 },
            new double[] { 1.00, 1.00, 0.00, 0.00, 0.00, 0.00, 1.00 },
            new double[] { 1.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.45 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
        };

        static readonly double[][] VendorHazard =
        {
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.45, 0.45, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 1.00, 0.45 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.45, 1.00, 0.45 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.45, 1.00, 1.00 },
            new double[] { 0.00, 0.00, 0.00, 0.45, 0.00, 1.00, 0.45 },
            new double[] { 0.00, 0.45, 0.00, 0.45, 0.00, 1.00, 1.00 },
            new double[] { 0.00, 1.00, 0.00, 0.00, 0.00, 1.00, 1.00 },
            new double[] { 0.00, 1.00, 0.45, 0.00, 0.45, 1.00, 1.00 },
            new double[] { 0.00, 1.00, 0.45, 0.00, 0.45, 1.00, 1.00 },
            new double[] { 0.00, 1.00, 0.45, 0.00, 0.45, 1.00, 1.00 },
            new double[] { 0.00, 1.00, 0.45, 0.00, 0.45, 1.00, 1.00 },
            new double[] { 0.00, 0.45, 1.00, 0.00, 1.00, 1.00, 1.00 },
            new double[] { 0.00, 0.00, 1.00, 0.00, 1.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 1.00, 0.00, 1.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 0.45, 0.45, 1.00, 1.00, 1.00 },
            new double[] { 0.00, 1.00, 0.45, 0.00, 0.45, 1.00, 1.00 },
            new double[] { 0.45, 0.00, 1.00, 0.00, 1.00, 0.45, 0.45 },
            new double[] { 0.45, 0.00, 0.45, 0.00, 0.45, 0.00, 1.00 },
            new double[] { 0.45, 0.45, 0.00, 0.00, 0.00, 0.45, 1.00 },
            new double[] { 0.00, 1.00, 0.00, 0.00, 0.00, 1.00, 1.00 },
            new double[] { 0.00, 0.45, 0.00, 0.00, 0.00, 1.00, 0.45 },
            new double[] { 0.45, 0.00, 0.00, 0.00, 0.00, 0.45, 0.45 },
            new double[] { 0.45, 0.00, 0.00, 0.00, 0.00, 0.00, 1.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 1.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.45 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
        };

        static readonly double[][] VendorGameOver =
        {
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 1.00, 1.00, 0.00, 0.00, 0.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 0.00, 0.00, 0.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 0.00, 0.00, 0.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 0.00, 0.00, 0.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 0.00, 0.00, 0.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 0.00, 0.00, 0.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 0.00, 0.00, 0.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 0.00, 0.00, 0.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 0.00, 0.00, 0.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 1.00, 1.00, 1.00, 1.00, 1.00 },
            new double[] { 0.00, 0.00, 1.00, 1.00, 1.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 1.00, 1.00, 1.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 1.00, 1.00, 1.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 1.00, 1.00, 1.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 1.00, 1.00, 1.00, 0.00, 0.00 },
            new double[] { 1.00, 1.00, 1.00, 1.00, 1.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 1.00, 1.00, 1.00, 1.00, 1.00 },
            new double[] { 0.00, 0.00, 0.00, 1.00, 0.00, 0.00, 0.00 },
            new double[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 },
            new double[] { 1.00, 1.00, 1.00, 1.00, 1.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 1.00, 1.00, 1.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 1.00, 1.00, 1.00, 1.00, 1.00 },
            new double[] { 1.00, 1.00, 1.00, 1.00, 1.00, 1.00, 1.00 },
                    new double[] { 1.00, 1.00, 1.00, 1.00, 1.00, 1.00, 1.00 },
        };


        static System.Timers.Timer? timer;
        static readonly object playerLock = new();
        static bool running;
        static SlashMode mode;
        static double phase;      // seconds, pace-scaled
        static double paceScale = 1.0;
        static double levelScale = 1.0;
        static bool blackDropLogged;

        // Start (or restart) the player for a host-rendered
        // animation at a Slash brightness level (0..3) and
        // interval (0..5 s). Called by SlashDeviceRear.Save when
        // the committed mode is one of the six; a restart resets
        // the phase, which is what an interval-slider commit (a
        // re-apply through SetSlash) therefore does.
        public static void Start(SlashMode animation, int brightness, int interval)
        {
            if (!IsAnimation(animation)) return;
            if (!RearLampArray.Available)
            {
                Logger.WriteLine($"SlashRearAnim: {animation} not started — the LampArray strip is unavailable");
                return;
            }
            lock (playerLock)
            {
                mode = animation;
                phase = 0;
                paceScale = interval <= 0 ? 1.0 : 2.0 / interval;
                levelScale = Math.Clamp(brightness, 0, 3) / 3.0;
                blackDropLogged = false;
                running = true;
            }
            Logger.WriteLine(IsVendorReproduction(animation)
                ? $"SlashRearAnim: {animation} (host-rendered from the ASUS preview GIF)"
                : $"SlashRearAnim: {animation} (host-rendered interpretation)");
            if (timer is null)
            {
                timer = new System.Timers.Timer(TickMs);
                timer.Elapsed += (_, _) => Tick();
            }
            timer.Interval = TickMs;
            timer.Start();
        }

        public static void Stop()
        {
            SlashMode? stopped = null;
            lock (playerLock)
            {
                if (running) stopped = mode;
                running = false;
            }
            timer?.Stop();
            if (stopped is not null)
                Logger.WriteLine($"SlashRearAnim: {stopped} stopped");
        }

        public static bool Running
        {
            get { lock (playerLock) return running; }
        }

        // One 50 ms player tick: advance the phase and emit the
        // frame. The timer calls this; the simulation harness
        // calls it directly.
        public static void Tick()
        {
            Color[] frame;
            SlashMode tickMode;
            double tickScale;
            double tickDim;
            lock (playerLock)
            {
                if (!running) return;
                // Suspended by the power policy (timeout blank /
                // off on battery): emit nothing. The policy has
                // already stopped the player and released the
                // bar; this gate keeps the invariant local, so a
                // tick that races the stop still cannot paint
                // over the blank.
                if (SlashRearPower.IsSuspended) return;
                phase += TickMs / 1000.0 * paceScale;
                if (!RearLampArray.Available) return;
                // The backend's effective tint: an exactly-black
                // stored rear colour counts as unset there (see
                // SlashDeviceRear.EffectiveTint), so a stored
                // picker black cannot multiply this player to
                // black the way it did before that fallback.
                // The battery-dim factor (SlashRearPower)
                // composes multiplicatively with the level scale:
                // rendered = pattern x tint x (level / 3) x dim.
                tickDim = SlashRearPower.BatteryDimFactor;
                tickScale = levelScale * tickDim;
                frame = Frame(mode, phase, RearLampArray.LampCount, RearLampArray.UpOrder, SlashDeviceRear.EffectiveTint, tickScale);
                tickMode = mode;
            }

            // Never emit an all-black frame from an
            // interpretation pattern: those have a non-zero
            // floor, so an all-zero frame can only be a
            // zero brightness scale leaking through (brightness
            // Off stops the player instead of starting it, so this
            // is a guard, not a path). The drop is logged once per
            // player session, with the cause named: this guard
            // used to swallow the exact symptom — a running
            // player emitting nothing — without a trace.
            bool anyLit = false;
            foreach (var c in frame)
                if (c.R != 0 || c.G != 0 || c.B != 0) { anyLit = true; break; }
            if (!anyLit && !IsVendorReproduction(tickMode))
            {
                if (!blackDropLogged)
                {
                    blackDropLogged = true;
                    var raw = Aura.RearColor;
                    string cause = raw.R == 0 && raw.G == 0 && raw.B == 0
                        ? "the stored rear colour is black (RGB 0,0,0)"
                        : tickDim <= 0
                            ? "the battery-dim factor is zero (slash_dim at 0% while on battery)"
                            : tickScale <= 0
                                ? "the brightness scale is zero"
                                : tickDim < 1.0
                                    ? "tint x pattern x brightness scale x battery dim produced no lit lamp"
                                    : "tint x pattern x brightness scale produced no lit lamp";
                    Logger.WriteLine($"SlashRearAnim: {tickMode} frames are all-black and are being suppressed - {cause}; nothing is being sent to the strip");
                }
                return;
            }

            RearLampArray.SetLamps(frame);
        }

        // The frame for an animation at a phase, in frame (strip)
        // order, ready for RearLampArray.SetLamps: the pattern is
        // evaluated in travel coordinates and placed through
        // upOrder (frame position of the u-th visited lamp), then
        // scaled by the brightness scale. Pure — the harness
        // asserts the patterns through this method.
        public static Color[] Frame(SlashMode animation, double phaseSeconds, int count, int[] upOrder, Color tint, double scale)
        {
            var frame = new Color[count];
            for (int u = 0; u < count; u++)
            {
                Color c = animation == SlashMode.Spectrum
                    ? SpectrumColor(u, count, phaseSeconds)
                    : ScaleColor(tint, Intensity(animation, u, count, phaseSeconds));
                frame[upOrder[u]] = ScaleColor(c, scale);
            }
            return frame;
        }

        // Per-lamp intensity of the tinted patterns, in travel
        // coordinates: u in [0, count), phase in seconds. The
        // interpretation patterns' floors are non-zero by
        // design; the vendor tables contain real zeros.
        static double Intensity(SlashMode animation, int u, int count, double p)
        {
            // Vendor reproductions play their measured tables:
            // the GIF frame at the phase, the lamp's segment.
            if (IsVendorReproduction(animation))
            {
                var (table, cycle) = animation switch
                {
                    SlashMode.Flow => (VendorFlow, 1.37),
                    SlashMode.Hazard => (VendorHazard, 2.12),
                    _ => (VendorGameOver, 1.69),
                };
                int frame = (int)(p % cycle / cycle * table.Length);
                int segment = Math.Clamp((int)((u + 0.5) * 7.0 / count), 0, 6);
                return table[frame][segment];
            }
            switch (animation)
            {
                case SlashMode.Bounce:
                {
                    // A soft segment ~3.6 lamps wide travelling the
                    // strip, reversing at the ends (cycle 4.4 s).
                    double s = Cycle(p, 4.4);
                    double tri = s < 0.5 ? s * 2 : 2 - s * 2;
                    double centre = tri * (count - 1);
                    double d = Math.Clamp(1 - Math.Abs(u - centre) / 1.8, 0, 1);
                    return 0.07 + 0.93 * Math.Pow(d, 1.5);
                }
                case SlashMode.Loading:
                {
                    // Progressive fill (5.6 s) with a pulsing head,
                    // then a full hold (1.4 s); cycle 7.0 s.
                    double t = p % 7.0;
                    if (t >= 5.6) return 1.0;
                    double head = t / 5.6 * count;
                    if (u < Math.Floor(head)) return 1.0;
                    if (u == Math.Floor(head)) return 0.55 + 0.45 * Math.Sin(p * 6);
                    return 0.06;
                }
                case SlashMode.Ramp:
                {
                    // Whole-strip brightness ramp (period 5 s).
                    double s = Cycle(p, 5.0);
                    double tri = s < 0.5 ? s * 2 : 2 - s * 2;
                    return 0.15 + 0.85 * tri;
                }
                default:
                    return 0;
            }
        }

        // Spectrum: one full rainbow across the strip, rotating
        // once per 6 s (hue in degrees, HSV with S = V = 1).
        static Color SpectrumColor(int u, int count, double p)
        {
            double hue = (u * 360.0 / count + p * 60) % 360;
            return HsvToRgb(hue, 1, 1);
        }

        static Color HsvToRgb(double h, double s, double v)
        {
            double c = v * s;
            double x = c * (1 - Math.Abs(h / 60 % 2 - 1));
            double r, g, b;
            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }
            return Color.FromArgb((int)(r * 255), (int)(g * 255), (int)(b * 255));
        }

        static double Cycle(double p, double period) => p % period / period;

        static Color ScaleColor(Color c, double scale) =>
            Color.FromArgb((int)(c.R * scale), (int)(c.G * scale), (int)(c.B * scale));
    }
}
