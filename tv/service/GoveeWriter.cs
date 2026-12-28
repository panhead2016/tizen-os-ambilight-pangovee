using System;
using System.Collections.Generic;
using System.Threading;

namespace Service
{
    // The Govee writer's pure pieces (v1.10.0), split out of GoveeBleOutput
    // so the test suite can exercise them (no Tizen dependencies — same
    // pattern as GoveeCrypto / GoveeWatchdog / GoveeZones).
    //
    // Why this file exists: until v1.9.0 the worker thread that planned
    // colours also wrote them, waiting for each GATT write task to complete
    // before issuing the next (GoveeTaskWait). A zone tick's 3–6 writes
    // therefore drained serially — waits, pacing measured from completion,
    // mailbox turnaround — and with latest-only coalescing the strip
    // perpetually displayed colours up to a tick old during motion:
    // Dalton's "horrible lag" on v1.9.0, whose send rate had tripled and
    // whose acks stayed ~12–24 ms fresh. The wait-per-write was the lag,
    // not the link. (The per-write completion time itself was never the
    // cost: when v1.10.0 finally measured it, writes complete in ~3 ms on
    // average — see GoveeWriteStats.)
    //
    // v1.10.0 splits planning from writing: the worker publishes the newest
    // desired strip state here; a dedicated writer thread owns the GATT
    // writes, re-planning from the newest state as each write slot frees,
    // so the colours on the wire are never more than about one write
    // latency behind the picture. The pieces below are the thread-safe
    // hand-off (mailbox), the write-latency measurement (stats), the
    // in-flight budget bookkeeping (tracker) that split needs, and — since
    // v1.11.0 — the abandon bookkeeping: a write that never completes is
    // abandoned in place (its slot freed, its commit rolled back) instead
    // of costing the session, and only a CLUSTER of abandons with no
    // completions between them is treated as a dead stack (the guard).
    // Since v1.12.0 the file also carries the colour interpolator: the
    // working colours the writer plans from, eased toward the capture's
    // targets so the strip glides between frames instead of stepping.
    // Since v1.13.0 the interpolator is UNWIRED from the send path (it
    // stays in this file — retained, tested, and commented at its class —
    // per the project's nothing-deleted convention) and the file carries
    // the colour-rate cap instead: GoveeColourCap, the slot gate that
    // holds colour writes to 10/second while the writer plans from the
    // newest desired state's exact colours again. Since v1.14.0 the cap
    // counts REPAINTS, not writes — a burst of up to MaxBurst colour
    // writes per slot — because the paint frame (GoveeZones.cs's
    // GoveePaintPlanner) made a zone repaint a fixed 4 writes and the
    // per-write slot starved it (see the cap's own comment). Since
    // v1.14.1 the stats accumulator also counts the interval's paint
    // SETS (repaints the planner latched), so the status line can put
    // the write count and the repaint count side by side: on the
    // 14-segment layout a clean interval's writes sit near sets×4,
    // and a window where writes run far ahead of that is a window of
    // abandon retries, not repaints.

    // One desired strip state, published by the worker (planner side) and
    // consumed by the writer. Immutable: a state is never mutated after
    // publication, so the hand-off needs no locking beyond the mailbox swap.
    //
    // Zones mode carries the per-segment target colours (segment order,
    // 3 bytes each — GoveeZoneMap.SegmentColours' output); the writer's
    // planner diffs them against what it has already handed to the stack.
    // Strip mode (the whole-strip fallback for non-14 layouts) carries one
    // colour plus a generation that changes on every publish: the fallback
    // has always resent its colour per capture frame, and the generation
    // is how the writer tells a fresh publish from the one it already
    // painted.
    sealed class GoveeDesiredState
    {
        public readonly byte[] SegmentTargets;   // zones mode; null in strip mode
        public readonly byte R, G, B;            // strip mode colour
        public readonly long Generation;         // strip mode publish counter

        private GoveeDesiredState(byte[] segmentTargets, byte r, byte g, byte b, long generation)
        {
            SegmentTargets = segmentTargets;
            R = r; G = g; B = b;
            Generation = generation;
        }

        public bool IsZones => SegmentTargets != null;

        public static GoveeDesiredState ForSegments(byte[] segmentTargets)
        {
            if (segmentTargets == null) throw new ArgumentNullException(nameof(segmentTargets));
            return new GoveeDesiredState(segmentTargets, 0, 0, 0, 0);
        }

        public static GoveeDesiredState ForStrip(byte r, byte g, byte b, long generation) =>
            new GoveeDesiredState(null, r, g, b, generation);
    }

    // The one-slot hand-off between the planner side and the writer: the
    // newest published state wins, a state the writer has not taken yet is
    // replaced (never queued), and Take() removes what it returns. This is
    // the same latest-only discipline the EdgeFrame mailbox has always had,
    // one level down — stale colours are dropped, never drained.
    sealed class GoveeStateMailbox
    {
        private GoveeDesiredState _slot;

        public void Publish(GoveeDesiredState state) => Interlocked.Exchange(ref _slot, state);

        public GoveeDesiredState Take() => Interlocked.Exchange(ref _slot, null);

        public void Clear() => Interlocked.Exchange(ref _slot, null);
    }

    // Write-latency accumulator for one status interval. Until v1.9.0 the
    // only latency evidence was negative: the 1000 ms slow-write threshold
    // never logged a completion, so the true per-write latency was never
    // measured directly. Every completed write now records its latency
    // here; the GoveeStatus line drains the accumulator every ~30 s and
    // reports count / average / max for the interval, so the retest can
    // state the distribution instead of inferring it. Since v1.11.0 the
    // accumulator also counts the interval's ABANDONED writes (writes the
    // stack never completed and the writer gave up on) — the retest's key
    // number now that an abandon costs a frame-group, not the session.
    sealed class GoveeWriteStats
    {
        private readonly object _gate = new object();
        private long _count;
        private long _sumMs;
        private long _maxMs;
        private long _abandons;
        private long _sets;

        public void Record(long latencyMs)
        {
            if (latencyMs < 0) latencyMs = 0;
            lock (_gate)
            {
                _count++;
                _sumMs += latencyMs;
                if (latencyMs > _maxMs) _maxMs = latencyMs;
            }
        }

        // A write was abandoned (never completed within the bound). It has
        // no latency to record — it never completed — only the count.
        public void RecordAbandon()
        {
            lock (_gate) _abandons++;
        }

        // A paint set was latched (v1.14.1): the planner emitted one
        // complete repaint. Drained separately from the write figures
        // (DrainSets) so the two counters can be read side by side in
        // the status line without changing Drain's shape for its other
        // consumers.
        public void RecordSet()
        {
            lock (_gate) _sets++;
        }

        public long DrainSets()
        {
            lock (_gate)
            {
                long sets = _sets;
                _sets = 0;
                return sets;
            }
        }

        // The interval's figures, resetting the accumulator. avgMs is the
        // mean latency over the interval (0 when nothing completed).
        public void Drain(out long count, out long avgMs, out long maxMs, out long abandons)
        {
            lock (_gate)
            {
                count = _count;
                avgMs = _count > 0 ? _sumMs / _count : 0;
                maxMs = _maxMs;
                abandons = _abandons;
                _count = 0;
                _sumMs = 0;
                _maxMs = 0;
                _abandons = 0;
            }
        }
    }

    // What the reap needs to dispose of one abandoned write: everything
    // the writer recorded at issue time so the write's optimistic effects
    // can be undone. Mask/Generation identify the planner commit the write
    // carried (a zone write's segment mask — a masked group's, or a paint
    // page's since v1.14.0; a whole-strip paint's generation); RetryPlain
    // is set only for session one-shots (power, brightness), whose plain
    // frame the writer re-queues — losing one would leave the lamp off or
    // dim for the whole session, where a lost colour frame is corrected
    // by the next plan.
    struct GoveeAbandonedWrite
    {
        public long Id;
        public string Kind;
        public long OutstandingMs;
        public ulong Mask;
        public long Generation;
        public byte[] RetryPlain;
    }

    // The writer's in-flight budget: how many GATT write tasks may be
    // outstanding at once, and which of them has been outstanding too long.
    //
    // The budget exists so writes can never accumulate: at most
    // MaxInFlight tasks are ever handed to the stack per session, and the
    // writer issues nothing more until one completes or is abandoned.
    //
    // Until v1.10.1 a write outstanding past the bound was declared
    // "wedged" and the session was torn down for it — the same "a write
    // completes in milliseconds or never" rule the old blocking wait
    // enforced, applied by inspection instead of by sitting in the wait.
    // A full night's logs (every build, 2026-12-28) falsified the
    // teardown: the wedge is per-WRITE roulette on this stack (roughly
    // one never-completing write per 300–900, independent of rate,
    // overlap, pacing and patience — see GOVEE_NOTES v1.11.0), the lamp
    // keeps acking around a wedged write, and every reconnect was
    // self-inflicted. Since v1.11.0 the reap ABANDONS the write instead
    // (TryAbandon): the entry is removed, the slot freed, and the caller
    // rolls the write's commit back — the session continues, and the
    // link's life is judged only by lamp traffic (the watchdog) and by
    // the abandon cluster guard. The abandoned task itself is never
    // awaited again; its late completion, if the stack ever produces
    // one, finds no entry here and is swallowed by the caller.
    sealed class GoveeWriteTracker
    {
        private sealed class Entry
        {
            public long Id;
            public string Kind;
            public long StartTicks;
            public ulong Mask;
            public long Generation;
            public byte[] RetryPlain;
        }

        private readonly object _gate = new object();
        private readonly List<Entry> _entries = new List<Entry>();
        private readonly int _maxInFlight;
        private long _nextId;

        public GoveeWriteTracker(int maxInFlight)
        {
            if (maxInFlight < 1) throw new ArgumentOutOfRangeException(nameof(maxInFlight));
            _maxInFlight = maxInFlight;
        }

        public int MaxInFlight => _maxInFlight;

        public int InFlight { get { lock (_gate) return _entries.Count; } }

        // Reserve a slot for a write about to be issued. Returns the
        // write's id, or -1 when the budget is exhausted (the caller waits
        // for a completion instead of issuing).
        public long Begin(string kind, long nowTicks) => Begin(kind, nowTicks, 0, -1, null);

        // As above, carrying the rollback descriptor the reap hands back
        // if this write is the one that never completes (see
        // GoveeAbandonedWrite).
        public long Begin(string kind, long nowTicks, ulong mask, long generation, byte[] retryPlain)
        {
            lock (_gate)
            {
                if (_entries.Count >= _maxInFlight) return -1;
                long id = ++_nextId;
                _entries.Add(new Entry
                {
                    Id = id,
                    Kind = kind,
                    StartTicks = nowTicks,
                    Mask = mask,
                    Generation = generation,
                    RetryPlain = retryPlain,
                });
                return id;
            }
        }

        // A write finished (completed, faulted or cancelled — the caller
        // classifies). False when the id is unknown: the write was
        // already abandoned by the reap, and its late finish is not news.
        public bool Complete(long id)
        {
            lock (_gate)
            {
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (_entries[i].Id != id) continue;
                    _entries.RemoveAt(i);
                    return true;
                }
                return false;
            }
        }

        // The reap: if the OLDEST outstanding write has been outstanding
        // for more than timeoutMs, remove it (freeing its slot) and hand
        // back its descriptor so the caller can roll its commit back and
        // count it. Strictly greater, matching GoveeTaskWait's "has not
        // completed within N ms" semantics. One write per call — the
        // caller loops if it wants them all.
        public bool TryAbandon(long nowTicks, int timeoutMs, out GoveeAbandonedWrite abandoned)
        {
            lock (_gate)
            {
                Entry oldest = null;
                foreach (var e in _entries)
                    if (oldest == null || e.StartTicks < oldest.StartTicks) oldest = e;
                if (oldest != null && nowTicks - oldest.StartTicks > timeoutMs)
                {
                    _entries.Remove(oldest);
                    abandoned = new GoveeAbandonedWrite
                    {
                        Id = oldest.Id,
                        Kind = oldest.Kind,
                        OutstandingMs = nowTicks - oldest.StartTicks,
                        Mask = oldest.Mask,
                        Generation = oldest.Generation,
                        RetryPlain = oldest.RetryPlain,
                    };
                    return true;
                }
                abandoned = default;
                return false;
            }
        }

        // Forget everything (session end). Late completions for forgotten
        // ids simply find nothing.
        public void Clear()
        {
            lock (_gate) _entries.Clear();
        }
    }

    // The cluster guard: when are abandoned writes a dead stack rather
    // than the background per-write roulette?
    //
    // The roulette is independent per write (measured worst case ~1 in
    // 300), so abandons in a healthy session are isolated — hundreds of
    // completions land between them. A stack queue-jam has the opposite
    // signature: EVERY write stops completing, so abandons arrive back
    // to back with no completion in between, each costing the full
    // abandon bound (200 ms since v1.12.1; 1500 ms before).
    // ClusterLimit consecutive abandons is
    // therefore the discriminator: under the roulette the chance of 4
    // in a row is ~(1/300)^3 ≈ 4e-8 per abandon — it does not happen —
    // while in a jam it fires ~0.8 s after the first wedge, ahead of the
    // traffic watchdog's 10 s (which the jam would trip anyway; a stray
    // notification can hold the watchdog off, but nothing holds this
    // off except a completion, and a completion is exactly what a jam
    // never produces). A rate window (e.g. ">5 abandons in 30 s") was
    // considered and rejected as the trigger: at a sweep's ~40
    // writes/s the roulette alone expects ~4 abandons per 30 s at the
    // pessimistic end of the measured rate, so a window count would
    // false-fire on exactly the content the abandon design exists to
    // save. The trailing-window count is still kept — for the drop's
    // log line, not for the decision.
    sealed class GoveeAbandonGuard
    {
        public const int ClusterLimit = 4;
        public const int WindowMs = 30000;

        private readonly object _gate = new object();
        private readonly Queue<long> _window = new Queue<long>();   // abandon ticks inside the window
        private int _consecutive;

        // One more write was abandoned. Returns true when the abandons
        // have clustered into a jam and the session should be dropped.
        // consecutive / windowCount describe the cluster for the log.
        public bool RecordAbandon(long nowTicks, out int consecutive, out int windowCount)
        {
            lock (_gate)
            {
                _consecutive++;
                _window.Enqueue(nowTicks);
                while (_window.Count > 0 && nowTicks - _window.Peek() > WindowMs) _window.Dequeue();
                consecutive = _consecutive;
                windowCount = _window.Count;
                return _consecutive >= ClusterLimit;
            }
        }

        // A write completed: the run of consecutive abandons is over.
        // (The window keeps its history — it is a rate record, not a
        // run.)
        public void RecordCompletion()
        {
            lock (_gate) _consecutive = 0;
        }

        public int Consecutive { get { lock (_gate) return _consecutive; } }
    }

    // The colour-rate cap (v1.13.0; burst form since v1.14.0): a pure
    // gate the writer consults before issuing a colour write. The gate
    // works in REPAINTS, not writes: a burst of up to MaxBurst colour
    // writes may issue back-to-back (each still spaced by the writer's
    // 25 ms pacing floor), and the next burst may not open until SlotMs
    // after the current one opened. A burst closes when it reaches
    // MaxBurst writes or when the writer reports the plan exhausted
    // (EndBurst — nothing left to send); the slot deadline is set by
    // the burst's FIRST write and never moves, so bursts cannot chain
    // into a continuous stream, and slots are spent, never banked:
    // after a long quiet stretch the gate is simply open, with no
    // catch-up burst owed. Asking (IsOpen) never consumes, so a write
    // that then fails to issue (the in-flight budget was busy with a
    // heartbeat) does not waste the burst. Writer-thread only, like
    // the planner it gates — no locking.
    //
    // Why a cap at all: the lamp displays a settled colour perfectly
    // and smears a fast stream. Dalton's v1.12.1 evidence splits
    // cleanly — "color looks great on solids," while the fast
    // rotating-gradient test at ~32 writes/s of easer intermediates
    // and resends rendered as faint, barely-tracking mud. The two send
    // rates Dalton ever praised were v1.7.1's ~7.5 writes/s
    // (whole-strip) and v1.8.0's sparse delta-only zone stream.
    //
    // Why the v1.14.0 burst form: v1.13.0's cap counted WRITES (one
    // per 100 ms slot), a discipline designed when a zone repaint cost
    // one masked frame per colour group (a handful, up to 14). A
    // repaint therefore took the better part of a second to drain
    // through the slots, and on the wheel test the strip showed a
    // smeared average of where the picture had been — "the wheel
    // doesnt even change colors now." The paint frame (v1.14.0) makes
    // a repaint a FIXED 4 writes, so the cap's natural unit becomes
    // the repaint: MaxBurst = 4 is exactly one full paint repaint, and
    // SlotMs = 100 caps repaints at 10/second — just above the capture
    // source's ~7 fps, so a steady-state repaint can start for every
    // capture frame with headroom, while the write ceiling stays
    // explicit (≤ MaxBurst writes per slot, and the 25 ms pacing floor
    // independently caps issue at 40 writes/s). The external regime
    // agrees: theoryofchao's TV app sustained 14.4–19.4 UPDATES/s
    // (whole-strip repaints of 4 paint messages) against the H2A41
    // with ~0.06 s strip replies — our 10 repaints/s ceiling sits
    // below their measured sustained rate. The gate governs COLOUR
    // writes only — zone paint pages, masked groups and whole-strip
    // paints. The heartbeat (fixed 2 s) and the connect one-shots
    // (power, brightness) are session upkeep and never wait for a
    // slot; the planner's 5 s full refresh rides the cap like any
    // other colour work (see GOVEE_NOTES v1.13.0 for why it needs no
    // exemption).
    sealed class GoveeColourCap
    {
        public const int SlotMs = 100;    // one repaint burst per 100 ms (10 repaints/second)
        public const int MaxBurst = 4;    // colour writes per burst: one full paint repaint

        private long _nextSlotTicks;      // 0: a session's first burst is immediate
        private int _burstUsed;           // colour writes issued in the open burst; 0: no burst open

        // The next tick at which a new burst may open (meaningful when
        // no burst is open; mid-burst it is the open burst's deadline).
        public long NextSlotTicks => _nextSlotTicks;

        // True while a burst is open — the writer is mid-repaint and
        // the remaining writes of that repaint may issue at once.
        public bool InBurst => _burstUsed > 0;

        // True when a colour write may issue now: a burst is open with
        // room left in it, or the slot has arrived. A peek — asking
        // never consumes.
        public bool IsOpen(long nowTicks) => _burstUsed > 0 || nowTicks >= _nextSlotTicks;

        // Record that a colour write issued at nowTicks. The first
        // write of a burst sets the slot deadline (the next burst
        // opens SlotMs after THIS one opened — bursts are measured
        // from their start, so a burst's own length never pushes its
        // successor); later writes of the same burst leave it alone.
        // The MaxBurst-th write closes the burst: the next colour
        // write waits for the slot like any fresh repaint.
        public void Consume(long nowTicks)
        {
            if (_burstUsed == 0) _nextSlotTicks = nowTicks + SlotMs;
            _burstUsed++;
            if (_burstUsed >= MaxBurst) _burstUsed = 0;
        }

        // Close the open burst early: the writer's plan is exhausted
        // (the lamp is current), so the repaint is over however many
        // writes it took. The slot deadline stands — a change a moment
        // later still waits for it — so an early-closed burst buys no
        // extra rate; it only stops a half-finished repaint's leftover
        // room from leaking into the next one.
        public void EndBurst() => _burstUsed = 0;
    }

    // The colour interpolator (v1.12.0): the pure easing the writer plans
    // from, so the strip glides between capture frames instead of stepping
    // between them.
    //
    // RETAINED BUT UNWIRED since v1.13.0: the writer no longer plans
    // from this class — it plans from the newest desired state's exact
    // colours, under the rate cap above. The v1.12.x TV tests indicted
    // the glide itself on this lamp: easing between saturated hues in
    // RGB space routes through desaturated chord colours, so at the
    // send rates the glide needs, the strip lives in muddy in-between
    // states (and the stream itself floods the lamp — see
    // GoveeColourCap). The class stays in the tree, with its tests,
    // because the project's convention is that nothing is deleted and
    // the arithmetic below is proven if a future lamp ever wants it.
    // See GOVEE_NOTES (v1.13.0).
    //
    // The capture delivers a new target roughly every 140 ms (~7 fps);
    // until v1.11.0 the writer planned straight from the newest target,
    // so the lamp jumped snapshot to snapshot — correct colours, visibly
    // stepped (Dalton's "still laggy" on the v1.11.0 retest, whose
    // freezes the abandon redesign had just killed). The interpolator
    // sits between the target and the planner: it owns a WORKING colour
    // per channel that chases the target, and the writer plans from the
    // working colours, so what reaches the lamp is the chase itself — a
    // stream of in-between colours.
    //
    // The chase is an exponential approach on a fixed tick: each tick a
    // channel closes HALF the remaining distance to its target (minimum
    // one count, never overshooting, each channel independent). Half
    // sounds abrupt; the numbers say otherwise. The largest gap that
    // glides at all is SnapDelta (below): from 96 counts the working
    // colour is within the planner's send tolerance (5) in 5 ticks
    // (125 ms — inside one capture interval) and exact in 8 (200 ms),
    // passing through 5–8 distinct in-between colours where the old path
    // showed one step. A quarter-step fraction was considered and
    // rejected: its tail is the problem — the same 96-count gap needs
    // ~15 ticks (~375 ms) to reach tolerance, a settle lag that would
    // itself read as the trailing this build exists to end. Typical
    // per-frame target movement on a sweep (~20–40 counts) settles
    // within tolerance in 3–4 ticks (75–100 ms).
    //
    // Scene cuts SNAP: when a new target lands more than SnapDelta
    // counts from the working colour on any channel of a segment, that
    // segment's working colour jumps straight to the target — a hard
    // cut stays a hard cut; only continuous motion glides. The test is
    // per segment, so a cut that changes half the frame snaps that half.
    // The threshold sits well above motion: at ~7 fps, moving a channel
    // by 96 counts inside one capture interval means ramping full scale
    // in ~0.38 s — faster than the sweeps and pans in test content or
    // broadcasts (a hue wheel's fastest channel moves ≲30 counts per
    // frame) — so motion never trips it; and a cut at or under the
    // threshold glides for at most ~200 ms, the smaller the cut the less
    // the glide can smear. The first target after construction snaps
    // wholesale: a session's first paint is the target itself, never a
    // glide in from black.
    sealed class GoveeInterpolator
    {
        // The tick: one step per TickMs at most. It equals the writer's
        // write-pacing floor (25 ms) on purpose — stepping faster than
        // writes can be issued would compute colours the wire cannot
        // carry; at the same rate, each tick's plan issues at the pacing
        // rate and the next tick re-plans from the newest working colour.
        public const int TickMs = 25;
        public const int SnapDelta = 96;

        private readonly int _channelsPerSegment;
        private readonly byte[] _work;
        private readonly byte[] _target;
        private bool _hasTarget;

        public GoveeInterpolator(int channelCount, int channelsPerSegment)
        {
            if (channelCount < 1) throw new ArgumentOutOfRangeException(nameof(channelCount));
            if (channelsPerSegment < 1 || channelCount % channelsPerSegment != 0)
                throw new ArgumentOutOfRangeException(nameof(channelsPerSegment));
            _channelsPerSegment = channelsPerSegment;
            _work = new byte[channelCount];
            _target = new byte[channelCount];
        }

        // The working colours, in the same layout as the targets. The
        // writer hands this array to the zone planner as its plan input;
        // it is mutated only by SetTargets / Step, on the writer thread.
        public byte[] Work => _work;

        // True when there is nothing to chase: no target yet, or the
        // working colours have arrived. A settled interpolator is the
        // writer's quiet state — no ticks, and no writes beyond the
        // heartbeat and the planner's periodic refresh.
        public bool Settled
        {
            get
            {
                if (!_hasTarget) return true;
                for (int i = 0; i < _work.Length; i++)
                    if (_work[i] != _target[i]) return false;
                return true;
            }
        }

        // Aim at new target colours (same length as the working array).
        // Segments whose target jumped by more than SnapDelta from the
        // working colour snap to it (see the class comment); the rest
        // keep their working colour and glide from where they are — a
        // retarget mid-glide never teleports a gliding segment.
        public void SetTargets(byte[] targets)
        {
            if (targets == null || targets.Length != _work.Length)
                throw new ArgumentException($"expected {_work.Length} target bytes", nameof(targets));
            if (!_hasTarget)
            {
                Array.Copy(targets, _work, targets.Length);
                Array.Copy(targets, _target, targets.Length);
                _hasTarget = true;
                return;
            }
            Array.Copy(targets, _target, targets.Length);
            for (int seg = 0; seg < _work.Length; seg += _channelsPerSegment)
            {
                int maxDelta = 0;
                for (int c = 0; c < _channelsPerSegment; c++)
                {
                    int d = Math.Abs(_target[seg + c] - _work[seg + c]);
                    if (d > maxDelta) maxDelta = d;
                }
                if (maxDelta <= SnapDelta) continue;
                for (int c = 0; c < _channelsPerSegment; c++)
                    _work[seg + c] = _target[seg + c];
            }
        }

        // Advance every channel one tick toward its target. Returns true
        // when at least one channel moved — the writer counts those
        // ticks as the interpolation stream's rate (the GoveeStatus
        // line's interp= figure).
        public bool Step()
        {
            if (!_hasTarget) return false;
            bool moved = false;
            for (int i = 0; i < _work.Length; i++)
            {
                int delta = _target[i] - _work[i];
                if (delta == 0) continue;
                int step = delta / 2;
                if (step == 0) step = delta > 0 ? 1 : -1;
                _work[i] = (byte)(_work[i] + step);
                moved = true;
            }
            return moved;
        }
    }
}
