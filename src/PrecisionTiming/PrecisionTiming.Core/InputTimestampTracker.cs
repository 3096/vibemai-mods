using System;

namespace PrecisionTiming.Core
{
    public enum InputTimestampSource
    {
        None = 0,
        AdxHid = 1,
        SerialTouch = 2,
        RawKeyboard = 3
    }

    // Pure, thread-safe edge-timestamp tracker for sub-millisecond input judgment
    // at locked 60 FPS. No Unity, Harmony, or Win32 dependencies.
    //
    // In stock 60 FPS, a physical edge waits 0..16.67 ms (mean 8.33 ms) for the
    // next Update() poll, then sits 1 frame (16.67 ms) in InputManager's [1]->[0]
    // FIFO buffer before NoteBase.Judge() reads NotesManager.GetCurrentMsec().
    // Total stock delay = 25.0 ms +/- 8.33 ms. Adding StockMeanFrameDelayMs
    // (25.0 ms) to the exact async arrival timestamp preserves the stock 60 FPS
    // mean judgment center while eliminating the 16.67 ms frame quantization.
    public sealed class InputTimestampTracker
    {
        public const int SideCount = 2;
        public const int ButtonCount = 8;
        public const int TouchAreaCount = 34;
        public const int AreaC1 = 16;
        public const int AreaC2 = 17;

        public const float StockMeanFrameDelayMs = 25.0f;
        public const float MaxEdgeAgeMs = 80.0f;
        public const float MaxFutureSlackMs = 40.0f;

        struct StampedEdge
        {
            public bool Valid;
            public float SongMsec;
            public InputTimestampSource Source;
        }

        sealed class EdgeQueue
        {
            const int Capacity = 8;
            readonly StampedEdge[] items = new StampedEdge[Capacity];
            int head;
            int count;

            public void Clear()
            {
                head = 0;
                count = 0;
            }

            public void Enqueue(float songMsec, InputTimestampSource source)
            {
                if (count == Capacity)
                {
                    head = (head + 1) % Capacity;
                    count--;
                }
                int tail = (head + count) % Capacity;
                items[tail].Valid = true;
                items[tail].SongMsec = songMsec;
                items[tail].Source = source;
                count++;
            }

            public void PruneOlderThan(float minMsec)
            {
                while (count > 0 && items[head].SongMsec < minMsec)
                {
                    head = (head + 1) % Capacity;
                    count--;
                }
            }

            public StampedEdge PopInWindow(float minMsec, float maxMsec)
            {
                PruneOlderThan(minMsec);
                while (count > 0)
                {
                    StampedEdge e = items[head];
                    head = (head + 1) % Capacity;
                    count--;
                    if (e.SongMsec <= maxMsec)
                    {
                        return e;
                    }
                }
                return default(StampedEdge);
            }
        }

        readonly object gate = new object();
        readonly EdgeQueue[,] buttonQueues = new EdgeQueue[SideCount, ButtonCount];
        readonly EdgeQueue[,] touchQueues = new EdgeQueue[SideCount, TouchAreaCount];
        readonly StampedEdge[,] frame1Button = new StampedEdge[SideCount, ButtonCount];
        readonly StampedEdge[,] frame0Button = new StampedEdge[SideCount, ButtonCount];
        readonly StampedEdge[,] frame1Touch = new StampedEdge[SideCount, TouchAreaCount];
        readonly StampedEdge[,] frame0Touch = new StampedEdge[SideCount, TouchAreaCount];

        public InputTimestampTracker()
        {
            for (int s = 0; s < SideCount; s++)
            {
                for (int b = 0; b < ButtonCount; b++) buttonQueues[s, b] = new EdgeQueue();
                for (int a = 0; a < TouchAreaCount; a++) touchQueues[s, a] = new EdgeQueue();
            }
        }

        public void Reset()
        {
            lock (gate)
            {
                for (int s = 0; s < SideCount; s++)
                {
                    for (int b = 0; b < ButtonCount; b++)
                    {
                        buttonQueues[s, b].Clear();
                        frame1Button[s, b] = default(StampedEdge);
                        frame0Button[s, b] = default(StampedEdge);
                    }
                    for (int a = 0; a < TouchAreaCount; a++)
                    {
                        touchQueues[s, a].Clear();
                        frame1Touch[s, a] = default(StampedEdge);
                        frame0Touch[s, a] = default(StampedEdge);
                    }
                }
            }
        }

        public void RecordButtonEdge(int side, int button, float songMsec, InputTimestampSource source)
        {
            if (side < 0 || side >= SideCount || button < 0 || button >= ButtonCount) return;
            if (float.IsNaN(songMsec) || float.IsInfinity(songMsec)) return;
            lock (gate)
            {
                buttonQueues[side, button].Enqueue(songMsec, source);
            }
        }

        public void RecordTouchEdge(int side, int area, float songMsec, InputTimestampSource source)
        {
            if (side < 0 || side >= SideCount || area < 0 || area >= TouchAreaCount) return;
            if (float.IsNaN(songMsec) || float.IsInfinity(songMsec)) return;
            lock (gate)
            {
                touchQueues[side, area].Enqueue(songMsec, source);
            }
        }

        public void OnFrameShift(float frameNowMsec, bool[,,] gameButtonDown, bool[,,] gamePanelDown)
        {
            float minMsec = frameNowMsec - MaxEdgeAgeMs;
            float maxMsec = frameNowMsec + MaxFutureSlackMs;
            lock (gate)
            {
                for (int s = 0; s < SideCount; s++)
                {
                    for (int b = 0; b < ButtonCount; b++)
                    {
                        frame0Button[s, b] = frame1Button[s, b];
                        bool down = gameButtonDown != null && gameButtonDown[1, s, b];
                        if (down)
                        {
                            frame1Button[s, b] = buttonQueues[s, b].PopInWindow(minMsec, maxMsec);
                        }
                        else
                        {
                            frame1Button[s, b] = default(StampedEdge);
                            buttonQueues[s, b].PruneOlderThan(minMsec);
                        }
                    }

                    for (int a = 0; a < TouchAreaCount; a++)
                    {
                        frame0Touch[s, a] = frame1Touch[s, a];
                        bool down = gamePanelDown != null && gamePanelDown[1, s, a];
                        if (down)
                        {
                            frame1Touch[s, a] = touchQueues[s, a].PopInWindow(minMsec, maxMsec);
                        }
                        else
                        {
                            frame1Touch[s, a] = default(StampedEdge);
                            touchQueues[s, a].PruneOlderThan(minMsec);
                        }
                    }
                }
            }
        }

        public bool TryResolveButtonNote(
            int side, int button, bool buttonDown, bool touchADown, float userOffsetMs,
            out float effectiveMsec, out InputTimestampSource source)
        {
            effectiveMsec = 0f;
            source = InputTimestampSource.None;
            if (side < 0 || side >= SideCount || button < 0 || button >= ButtonCount) return false;

            StampedEdge best = default(StampedEdge);
            lock (gate)
            {
                if (buttonDown && frame0Button[side, button].Valid)
                {
                    best = frame0Button[side, button];
                }
                if (touchADown && frame0Touch[side, button].Valid)
                {
                    StampedEdge t = frame0Touch[side, button];
                    if (!best.Valid || t.SongMsec < best.SongMsec)
                    {
                        best = t;
                    }
                }
            }
            if (!best.Valid) return false;
            effectiveMsec = best.SongMsec + StockMeanFrameDelayMs + userOffsetMs;
            source = best.Source;
            return true;
        }

        public bool TryResolveTouchNote(
            int side, int area, bool isAreaC, float userOffsetMs,
            out float effectiveMsec, out InputTimestampSource source)
        {
            effectiveMsec = 0f;
            source = InputTimestampSource.None;
            if (side < 0 || side >= SideCount) return false;

            StampedEdge best = default(StampedEdge);
            lock (gate)
            {
                if (isAreaC)
                {
                    if (frame0Touch[side, AreaC1].Valid) best = frame0Touch[side, AreaC1];
                    if (frame0Touch[side, AreaC2].Valid)
                    {
                        StampedEdge c2 = frame0Touch[side, AreaC2];
                        if (!best.Valid || c2.SongMsec < best.SongMsec) best = c2;
                    }
                }
                else if (area >= 0 && area < TouchAreaCount && frame0Touch[side, area].Valid)
                {
                    best = frame0Touch[side, area];
                }
            }
            if (!best.Valid) return false;
            effectiveMsec = best.SongMsec + StockMeanFrameDelayMs + userOffsetMs;
            source = best.Source;
            return true;
        }

        public static string ShortTag(InputTimestampSource src)
        {
            switch (src)
            {
                case InputTimestampSource.AdxHid: return "HID";
                case InputTimestampSource.SerialTouch: return "TP";
                case InputTimestampSource.RawKeyboard: return "KB";
                default: return "";
            }
        }
    }
}
