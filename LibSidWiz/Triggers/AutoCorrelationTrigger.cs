using System;
#if DEBUG
using System.Diagnostics;
using System.Text;
#endif

namespace LibSidWiz.Triggers
{
    /// <summary>
    /// This trigger algorithm looks for the point where the signal is most similar to the trigger point chosen in the previous frame,
    /// i.e. the point where the autocorrelation is highest. This is a good point to trigger on,
    /// as it is likely to be a stable point in the waveform.
    /// If there are multiple points that match in the same frame, we pick the one closest to the centre.
    /// </summary>
    // ReSharper disable once UnusedType.Global
    // ReSharper disable once UnusedMember.Global
    internal class AutoCorrelationTrigger: ITriggerAlgorithm
    {
        private bool IsZeroCrossing(Channel channel, int index)
        {
            if (index <= 0)
            {
                return false;
            }

            var prev = channel.GetSample(index - 1);
            var curr = channel.GetSample(index);

            // Check if sign changes between previous and current sample
            return (prev < 0 && curr >= 0) || (prev > 0 && curr <= 0);
        }

        public int GetTriggerPoint(Channel channel, int startIndex, int endIndex, int previousIndex)
        {
            var centre = (startIndex + endIndex) / 2;

            // If we don't have a previous trigger, we can't correlate
            if (previousIndex < 0)
            {
                return centre;
            }

            // Ensure there is something to search
            var range = endIndex - startIndex;
            if (range <= 4)
            {
                return centre;
            }

            // Window length used for correlation. Keep it bounded for performance.
            var windowLength = Math.Min(256, range);

            // We will only compare positions that can fit the full window inside the search range
            var maxStart = endIndex - windowLength;

            var bestCorrelation = double.MinValue;
            var bestOffset = -1;
            var bestAtZeroCrossing = false;

            // Precompute the energy of the reference window starting at previousIndex
            var referenceWindowEnergy = 0.0;
            for (var k = 0; k < windowLength; ++k)
            {
                var s = channel.GetSample(previousIndex + k);
                referenceWindowEnergy += s * s;
            }

            if (referenceWindowEnergy <= 0.0)
            {
                // Nothing to match against
                return centre;
            }

            // For each candidate start in the frame
            for (var i = startIndex; i <= maxStart; ++i)
            {
                var sumXY = 0.0;
                var sumY2 = 0.0;

                for (var k = 0; k < windowLength; ++k)
                {
                    var a = channel.GetSample(previousIndex + k);
                    var b = channel.GetSample(i + k);
                    sumXY += a * b;
                    sumY2 += b * b;
                }

                if (sumY2 <= 0.0)
                {
                    continue;
                }

                var corr = sumXY / Math.Sqrt(referenceWindowEnergy * sumY2);
                var isZeroCrossing = IsZeroCrossing(channel, i);

                // Prefer zero crossing matches; within same zero crossing status, prefer larger correlation
                if (isZeroCrossing && !bestAtZeroCrossing)
                {
                    // Prefer zero crossing over non-zero crossing
                    bestCorrelation = corr;
                    bestOffset = i;
                    bestAtZeroCrossing = true;
                }
                else if (isZeroCrossing == bestAtZeroCrossing)
                {
                    // Same zero crossing status; prefer larger correlation
                    if (corr > bestCorrelation + 1e-12)
                    {
                        bestCorrelation = corr;
                        bestOffset = i;
                    }
                    else if (Math.Abs(corr - bestCorrelation) <= 1e-12 && bestOffset >= 0)
                    {
                        // On correlation tie, prefer candidate closer to centre
                        if (Math.Abs(i - centre) < Math.Abs(bestOffset - centre))
                        {
                            bestOffset = i;
                        }
                    }
                }
            }

            return bestOffset;
        }
    }
}
