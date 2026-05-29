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
        public int GetTriggerPoint(Channel channel, int startIndex, int endIndex, int previousIndex)
        {
            // If we don't have a previous trigger, we can't correlate
            if (previousIndex < 0)
            {
                return (startIndex + endIndex) / 2;
            }

            // Ensure there is something to search
            int range = endIndex - startIndex;
            if (range <= 4)
            {
                return (startIndex + endIndex) / 2;
            }

            // Window length used for correlation. Keep it bounded for performance.
            int windowLength = Math.Min(256, range);

            // We will only compare positions that can fit the full window inside the search range
            int maxStart = endIndex - windowLength;

            double bestCorr = double.MinValue;
            int bestOffset = -1;
            int centre = (startIndex + endIndex) / 2;

            // Precompute the energy of the reference window starting at previousIndex
            double refEnergy = 0.0;
            for (int k = 0; k < windowLength; ++k)
            {
                var s = channel.GetSample(previousIndex + k);
                refEnergy += s * s;
            }

            if (refEnergy <= 0.0)
            {
                // Nothing to match against
                return (startIndex + endIndex) / 2;
            }

            // For each candidate start in the frame
            for (int i = startIndex; i <= maxStart; ++i)
            {
                double sumXY = 0.0;
                double sumY2 = 0.0;

                for (int k = 0; k < windowLength; ++k)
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

                double corr = sumXY / Math.Sqrt(refEnergy * sumY2);

                // Prefer larger correlation; on tie prefer candidate closer to centre
                if (corr > bestCorr + 1e-12)
                {
                    bestCorr = corr;
                    bestOffset = i;
                }
                else if (Math.Abs(corr - bestCorr) <= 1e-12 && bestOffset >= 0)
                {
                    if (Math.Abs(i - centre) < Math.Abs(bestOffset - centre))
                    {
                        bestOffset = i;
                    }
                }
            }

#if DEBUG
            try
            {
                Debug.WriteLine($"AutoCorrelation: bestCorr={bestCorr}, bestOffset={bestOffset}");
            }
            catch
            {
                // ignored in release if Debug isn't available
            }
#endif

            return bestOffset;
        }
    }
}
