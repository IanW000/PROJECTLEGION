using System;
using System.Globalization;
using System.IO;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;

namespace ProjectLegion.Gameplay
{
    internal sealed class BenchmarkSeparation
    {
        internal const float Radius = 1.4f;
        internal const float Minimum = .69998f;
        private readonly int2 _size;
        private readonly int[] _heads;
        private readonly int[] _next;

        internal BenchmarkSeparation(int2 gridSize, int count)
        {
            _size = (int2)math.ceil((float2)gridSize / Radius);
            _heads = new int[_size.x * _size.y];
            _next = new int[count];
        }

        // An endpoint pair no farther than Radius must be in this bin or an adjacent bin.
        // Insert after querying so every candidate pair is evaluated at most once.
        internal struct Sample
        {
            internal float MinimumDistance, ViolationDistance;
            internal long Candidates, Violations;
            internal int First, Second;
        }

        internal float Measure(float2[] positions) => Collect(positions).MinimumDistance;

        internal Sample Collect(float2[] positions)
        {
            Array.Fill(_heads, -1);
            float best = float.PositiveInfinity;
            var sample = new Sample { First = -1, Second = -1, ViolationDistance = float.NaN };
            for (int i = 0; i < positions.Length; i++)
            {
                int2 cell = (int2)math.floor(positions[i] / Radius);
                if (math.any(cell < 0) || math.any(cell >= _size))
                    throw new InvalidOperationException("Benchmark safety sample is outside the bucket grid.");
                for (int y = math.max(0, cell.y - 1); y <= math.min(_size.y - 1, cell.y + 1); y++)
                for (int x = math.max(0, cell.x - 1); x <= math.min(_size.x - 1, cell.x + 1); x++)
                    for (int j = _heads[y * _size.x + x]; j >= 0; j = _next[j])
                    {
                        sample.Candidates++;
                        float distance = math.distancesq(positions[i], positions[j]);
                        if (distance <= Radius * Radius) best = math.min(best, distance);
                        if (distance < Minimum * Minimum && math.sqrt(distance) < Minimum)
                        {
                            if (sample.Violations++ == 0)
                            {
                                sample.First = j;
                                sample.Second = i;
                                sample.ViolationDistance = math.sqrt(distance);
                            }
                        }
                    }
                int bucket = cell.y * _size.x + cell.x;
                _next[i] = _heads[bucket];
                _heads[bucket] = i;
            }
            sample.MinimumDistance = math.sqrt(best);
            return sample;
        }
    }

    internal sealed class GameplayBenchmarkCapture : IDisposable
    {
        internal const int FrameCapacity = 60000;
        private readonly ProfilerRecorder _main = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "Main Thread");
        private readonly ProfilerRecorder _render = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "Render Thread");
        private readonly ProfilerRecorder _gc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
        private readonly ProfilerRecorder _memory = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Total Used Memory");
        private readonly FrameTiming[] _timing = new FrameTiming[1];
        private ulong _lastTiming;
        private readonly Frame[] _frames = new Frame[FrameCapacity];
        private int _count;
        internal bool Full => _count == _frames.Length;

        private struct Frame
        {
            public int Index, Step, Steps;
            public double Seconds, Duration, Main, Render, Gpu, Gc, Memory;
        }

        internal void Record(int frame, int step, int steps, double wall, double duration)
        {
            if (_count == _frames.Length) return;
            double gpu = double.NaN;
            if (FrameTimingManager.IsFeatureEnabled())
            {
                FrameTimingManager.CaptureFrameTimings();
                if (FrameTimingManager.GetLatestTimings(1, _timing) == 1 && _timing[0].frameStartTimestamp != _lastTiming)
                {
                    _lastTiming = _timing[0].frameStartTimestamp;
                    if (_timing[0].gpuFrameTime > 0) gpu = _timing[0].gpuFrameTime;
                }
            }
            _frames[_count++] = new Frame
            {
                Index = frame, Step = step, Steps = steps, Seconds = wall, Duration = duration,
                Main = Value(_main, 1e-6), Render = Value(_render, 1e-6), Gpu = gpu,
                Gc = Value(_gc, 1), Memory = Value(_memory, 1)
            };
        }

        internal void Export(string path, GameplayBenchmarkRunner.RunSummary summary)
        {
            using var writer = new StreamWriter(path);
            writer.WriteLine("render_frame,simulation_step,simulation_steps_in_frame,wall_s,frame_ms,main_ms,render_ms,gpu_ms,gc_bytes,total_used_bytes,phase");
            var durations = new double[_count];
            int samples = 0;
            for (int i = 0; i < _count; i++)
            {
                Frame f = _frames[i];
                string phase = f.Step < 0 ? "warmup" : f.Step == 0 ? "command" :
                    summary.firstCompletionStep >= 0 && f.Step >= summary.firstCompletionStep ? "post_first_arrival" : "active";
                writer.WriteLine($"{f.Index},{f.Step},{f.Steps},{Number(f.Seconds)},{Number(f.Duration)},{Number(f.Main)},{Number(f.Render)},{Number(f.Gpu)},{Number(f.Gc)},{Number(f.Memory)},{phase}");
                if (f.Step >= 0 && f.Duration > 0) durations[samples++] = f.Duration;
            }
            Array.Sort(durations, 0, samples);
            summary.frameSamples = samples;
            summary.medianMs = Quantile(.5);
            summary.p95Ms = Quantile(.95);
            summary.p99Ms = Quantile(.99);
            summary.frameBufferFull = _count == _frames.Length;

            double Quantile(double fraction) => samples == 0 ? -1 : durations[(int)Math.Ceiling(fraction * samples) - 1];
        }

        internal static string Number(double value) => double.IsNaN(value) ? "NA" : value.ToString("F6", CultureInfo.InvariantCulture);
        private static double Value(ProfilerRecorder recorder, double scale) =>
            recorder.Valid && recorder.Count > 0 ? recorder.LastValue * scale : double.NaN;

        public void Dispose()
        {
            _main.Dispose();
            _render.Dispose();
            _gc.Dispose();
            _memory.Dispose();
        }
    }
}
