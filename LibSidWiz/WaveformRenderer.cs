using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LibSidWiz.Outputs;
using SkiaSharp;
using SkiaSharp.Views.Desktop;

namespace LibSidWiz
{
    /// <summary>
    /// Class responsible for rendering
    /// </summary>
    public class WaveformRenderer
    {
        private readonly List<Channel> _channels = [];

        public int Width { get; set; }
        public int Height { get; set; }
        public int Columns { get; set; }
        public int SamplingRate { get; set; }
        public int FramesPerSecond { get; set; }
        public Color BackgroundColor { get; set; } = Color.Black;
        public Image BackgroundImage { get; set; }
        public Rectangle RenderingBounds { get; set; }

        public void AddChannel(Channel channel)
        {
            _channels.Add(channel);
        }

        public void Render(IList<IGraphicsOutput> outputs, int numThreads, bool verboseLogging)
        {
            int numFrames = (int)(_channels.Max(c => c.SampleCount) * FramesPerSecond / SamplingRate);
            var length = TimeSpan.FromSeconds((double)numFrames / FramesPerSecond);

            int frameIndex = 0;
            Render(0, numFrames, (bm, rawData) =>
            {
                double fractionComplete = (double) ++frameIndex / numFrames;
                foreach (var output in outputs)
                {
                    output.Write(bm, rawData, fractionComplete, length);
                }
            }, numThreads >= 1 ? numThreads : Environment.ProcessorCount);
        }

        /// <summary>
        /// Renders a range of frames into the given destination image, calling back the handler for each one
        /// </summary>
        private void Render(int startFrame, int endFrame, Action<SKImage, byte[]> onFrame, int numThreads)
        {
            // Default rendering bounds if not set
            var renderingBounds = RenderingBounds;
            if (renderingBounds.Width == 0 || renderingBounds.Height == 0)
            {
                renderingBounds = new Rectangle(0, 0, Width, Height);
            }

            // Compute channel bounds
            var numRows = _channels.Count / Columns + (_channels.Count % Columns == 0 ? 0 : 1);
            for (int i = 0; i < _channels.Count; ++i)
            {
                int ChannelX(int column1) => column1 * renderingBounds.Width / Columns + renderingBounds.Left;
                int ChannelY(int row1) => row1 * renderingBounds.Height / numRows + renderingBounds.Top;

                var channel = _channels[i];
                var column = i % Columns;
                var row = i / Columns;
                // Compute sizes as difference to next one to avoid off-by-one errors
                var x = ChannelX(column);
                var y = ChannelY(row);
                channel.Bounds = new Rectangle(x, y, ChannelX(column + 1) - x, ChannelY(row + 1) - y);
            }

            // We generate our "base image"
            var templateData = new byte[Width * Height * 4];
            GCHandle pinnedArray = GCHandle.Alloc(templateData, GCHandleType.Pinned);
            try
            {
                using var templateImage = new Bitmap(Width, Height, Width * 4, PixelFormat.Format32bppPArgb, pinnedArray.AddrOfPinnedObject());
                GenerateTemplate(templateImage);

                // We want to do a few things in parallel:
                // 1. For each frame, for each channel, get the previous frame trigger point
                // 2. Find the next trigger point
                // 3. When a frame has all the channels' trigger points, draw it
                // 4. Call the callback in strict frame order
                // #3 is the slowest part, but we'd like to somewhat parallelize parts 1-2 as well.
                // So we do that in parallel, in a task, emitting into a here...
                var pendingFrameInfos = new ConcurrentDictionary<int, FrameInfo>();
                // The limit here ensures the queue blocks producers
                var queue = new BlockingCollection<FrameInfo>(numThreads * 2);
                var numChannelsWithData = _channels.Count(x => x.HasData);
                if (numChannelsWithData > 0)
                {
                    var triggerPointGenerationTasks = new List<Task>();
                    for (int channelIndex = 0; channelIndex < _channels.Count; ++channelIndex)
                    {
                        var channel = _channels[channelIndex];
                        // If the channel doesn't have data, then do nothing
                        if (!channel.HasData)
                        {
                            continue;
                        }

                        var thisChannelIndex = channelIndex;
                        triggerPointGenerationTasks.Add(Task.Factory.StartNew(() =>
                        {
                            while (channel.Loading)
                            {
                                Task.Delay(TimeSpan.FromMilliseconds(100));
                            }
                            // Initial "previous trigger point" is unknown
                            var triggerPoint = -1;
                            // For each frame...
                            for (var frameIndex = startFrame; frameIndex < endFrame; ++frameIndex)
                            {
                                // Get or create the info for this frame
                                var frameStart = frameIndex * SamplingRate / FramesPerSecond;
                                var frameEnd = (frameIndex + 1) * SamplingRate / FramesPerSecond;
                                var frameSamples = frameEnd - frameStart;
                                var frameInfo = pendingFrameInfos.GetOrAdd(frameIndex,
                                    new FrameInfo { FrameIndex = frameIndex });

                                // Compute the trigger point, and store it for the next iteration
                                triggerPoint = channel.GetTriggerPoint(
                                    frameStart,
                                    frameSamples,
                                    triggerPoint);

                                frameInfo.ChannelTriggerPoints[thisChannelIndex] = triggerPoint;

                                // If the frame is "done" then we can emit it to the queue for rendering
                                if (frameInfo.ChannelTriggerPoints.Count == numChannelsWithData)
                                {
                                    // ReSharper disable once AccessToDisposedClosure
                                    queue.Add(frameInfo);
                                    pendingFrameInfos.TryRemove(frameIndex, out _);
                                }
                            }
                        }));
                    }

                    // Complete the queue when all tasks are done
                    Task.WhenAll(triggerPointGenerationTasks).ContinueWith(_ => queue.CompleteAdding());
                }
                else
                {
                    // Add dummies for all frames
                    for (var frameIndex = startFrame; frameIndex < endFrame; ++frameIndex)
                    {
                        queue.Add(new FrameInfo{FrameIndex = frameIndex});
                    }

                    queue.CompleteAdding();
                }

                // Then we want to make a bunch of objects to consume from the queue, as it is filled up, in parallel.
                // These are tricky because they will want to emit bitmaps, which need to be passed to the renderers in order.
                // To do that, a simple FIFO is not enough; we want it to also be ordered by frame index and only consume in order.
                var renderedFrames = new ConcurrentDictionary<int, FrameInfo>();
                var frameReadySignal = new AutoResetEvent(false);
                // Then we kick off some parallel threads to do the rendering, consuming from queue and emitting to renderedFrames indexed by frame index
                foreach (var _ in Enumerable.Range(0, numThreads))
                {
                    Task.Factory.StartNew(() =>
                    {
                        // We make a thread-local image to render into
                        // This is the raw data buffer we use to store the generated image.
                        // We need it in this form, so we can pass it to FFMPEG.
                        var rawData = new byte[Width * Height * 4];
                        // We also need to "pin" it so the bitmap can be based on it.
                        var innerPinnedArray = GCHandle.Alloc(rawData, GCHandleType.Pinned);

                        // Prepare the pens and brushes we will use
                        var linePaints = _channels.Select(c => c.LineColor == Color.Transparent || c.LineWidth <= 0
                            ? null
                            : new SKPaint {
                                Color = new SKColor(c.LineColor.R, c.LineColor.G, c.LineColor.B, c.LineColor.A),
                                StrokeWidth = c.LineWidth,
                                IsAntialias = c.SmoothLines,
                                Style = SKPaintStyle.Stroke,
                                StrokeMiter = c.LineWidth,
                                StrokeJoin = SKStrokeJoin.Bevel
                            }).ToList();
                        var fillPaints = _channels.Select(c => c.FillColor == Color.Transparent
                            ? null
                            : new SKPaint {
                                Color = new SKColor(c.FillColor.R, c.FillColor.G, c.FillColor.B, c.FillColor.A),
                                IsAntialias = c.SmoothLines,
                                Style = SKPaintStyle.Fill
                            }).ToList();

                        try
                        {
                            using var pixmap = new SKPixmap(new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Opaque), innerPinnedArray.AddrOfPinnedObject());
                            using var image = SKImage.FromPixels(pixmap);
                            using var surface = SKSurface.Create(pixmap.Info, innerPinnedArray.AddrOfPinnedObject());

                            // Prepare buffers to hold the line coordinates
                            var path = new SKPath();
                            var fillPath = new SKPath();

                            while (!queue.IsCompleted)
                            {
                                // Get a frame to work on. This may block.
                                var frame = queue.Take();
                                var g = surface.Canvas;

                                // Copy from the template
                                Buffer.BlockCopy(templateData, 0, rawData, 0, templateData.Length);

                                // For each channel...
                                for (var channelIndex = 0; channelIndex < _channels.Count; ++channelIndex)
                                {
                                    var channel = _channels[channelIndex];
                                    if (channel.IsEmpty) continue;

                                    if (!string.IsNullOrEmpty(channel.ErrorMessage))
                                        g.DrawText(
                                            channel.ErrorMessage, 
                                            new SKPoint(channel.Bounds.Left + channel.Bounds.Width / 2.0f, channel.Bounds.Top + channel.Bounds.Height / 2.0f), 
                                            new SKPaint
                                            {
                                                Typeface = SKTypeface.Default,
                                                Color = SKColors.Red,
                                                TextAlign = SKTextAlign.Center,
                                            });
                                    else if (channel.Loading)
                                        g.DrawText(
                                            "Loading data...",
                                            new SKPoint(channel.Bounds.Left + channel.Bounds.Width / 2.0f, channel.Bounds.Top + channel.Bounds.Height / 2.0f), 
                                            new SKPaint
                                            {
                                                Typeface = SKTypeface.Default,
                                                Color = SKColors.Green,
                                                TextAlign = SKTextAlign.Center,
                                            });
                                    else if (channel.IsSilent && !channel.RenderIfSilent)
                                        g.DrawText(
                                            "This channel is silent",
                                            new SKPoint(channel.Bounds.Left + channel.Bounds.Width / 2.0f, channel.Bounds.Top + channel.Bounds.Height / 2.0f), 
                                            new SKPaint
                                            {
                                                Typeface = SKTypeface.Default,
                                                Color = SKColors.Yellow,
                                                TextAlign = SKTextAlign.Center,
                                            });
                                    else
                                        // ReSharper disable once AccessToDisposedClosure
                                        RenderWave(g, channel, frame.ChannelTriggerPoints[channelIndex],
                                            linePaints[channelIndex], fillPaints[channelIndex], path, fillPath, channel.FillBase);
                                }

                                // We "lend" the data to the frame info temporarily
                                frame.Bitmap = image;
                                frame.RawData = rawData;
                                renderedFrames.TryAdd(frame.FrameIndex, frame);
                                // Signal the consuming thread
                                frameReadySignal.Set();
                                // Wait for it to finish consuming
                                frame.BitmapConsumed.WaitOne();
                            }
                        }
                        finally
                        {
                            innerPinnedArray.Free();
                            foreach (var paint in linePaints.Concat(fillPaints))
                            {
                                paint?.Dispose();
                            }
                        }
                    }, TaskCreationOptions.LongRunning);
                }

                // Finally, we consume the queue
                for (var frameIndex = startFrame; frameIndex < endFrame; frameIndex++)
                {
                    FrameInfo frame;
                    while (!renderedFrames.TryGetValue(frameIndex, out frame))
                    {
                        // Wait for the dictionary to have this index
                        frameReadySignal.WaitOne();
                    }

                    // Emit the frame
                    onFrame(frame.Bitmap, frame.RawData);
                    frame.BitmapConsumed.Set();
                    renderedFrames.TryRemove(frameIndex, out _);
                }
            }
            finally
            {
                pinnedArray.Free();
            }
        }
        private class FrameInfo
        {
            public int FrameIndex { get; set; }
            public ConcurrentDictionary<int, int> ChannelTriggerPoints { get; } = new();
            public SKImage Bitmap { get; set; }
            public byte[] RawData { get; set; }
            public AutoResetEvent BitmapConsumed { get; } = new(false);
        }

        private void GenerateTemplate(Image template)
        {
            // Draw it
            using var g = Graphics.FromImage(template);
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            if (BackgroundImage != null)
            {
                // Fill with the background image
                using var attribute = new ImageAttributes();
                attribute.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(
                    BackgroundImage,
                    new Rectangle(0, 0, Width, Height),
                    0,
                    0,
                    BackgroundImage.Width,
                    BackgroundImage.Height,
                    GraphicsUnit.Pixel,
                    attribute);
            }
            else
            {
                // Fill background
                using var brush = new SolidBrush(BackgroundColor);
                g.FillRectangle(brush, -1, -1, Width + 1, Height + 1);
            }

            foreach (var channel in _channels)
            {
                if (channel.BackgroundColor != Color.Transparent)
                {
                    using var b = new SolidBrush(channel.BackgroundColor);
                    g.FillRectangle(b, channel.Bounds);
                }

                if (channel.ZeroLineColor != Color.Transparent && channel.ZeroLineWidth > 0)
                {
                    using var pen = new Pen(channel.ZeroLineColor, channel.ZeroLineWidth);
                    // Draw the zero line
                    g.DrawLine(
                        pen,
                        channel.Bounds.Left,
                        channel.Bounds.Top + channel.Bounds.Height / 2,
                        channel.Bounds.Right,
                        channel.Bounds.Top + channel.Bounds.Height / 2);
                }

                if (channel.BorderWidth > 0 && channel.BorderColor != Color.Transparent)
                {
                    using var pen = new Pen(channel.BorderColor, channel.BorderWidth);
                    if (channel.BorderEdges)
                    {
                        // We want all edges to show equally.
                        // To achieve this, we need to artificially pull the edges in 1px on the right and bottom.
                        g.DrawRectangle(
                            pen,
                            channel.Bounds.Left,
                            channel.Bounds.Top,
                            channel.Bounds.Width - (channel.Bounds.Right == RenderingBounds.Right ? 1 : 0),
                            channel.Bounds.Height -
                            (channel.Bounds.Bottom == RenderingBounds.Bottom ? 1 : 0));
                    }
                    else
                    {
                        // We want to draw all lines which are not on the rendering bounds
                        if (channel.Bounds.Left != RenderingBounds.Left)
                        {
                            g.DrawLine(pen, channel.Bounds.Left, channel.Bounds.Top, channel.Bounds.Left,
                                channel.Bounds.Bottom);
                        }

                        if (channel.Bounds.Top != RenderingBounds.Top)
                        {
                            g.DrawLine(pen, channel.Bounds.Left, channel.Bounds.Top, channel.Bounds.Right,
                                channel.Bounds.Top);
                        }

                        if (channel.Bounds.Right != RenderingBounds.Right)
                        {
                            g.DrawLine(pen, channel.Bounds.Right, channel.Bounds.Top, channel.Bounds.Right,
                                channel.Bounds.Bottom);
                        }

                        if (channel.Bounds.Bottom != RenderingBounds.Bottom)
                        {
                            g.DrawLine(pen, channel.Bounds.Left, channel.Bounds.Bottom,
                                channel.Bounds.Right, channel.Bounds.Bottom);
                        }
                    }
                }

                if (channel.LabelFont != null && channel.LabelColor != Color.Transparent)
                {
                    g.TextRenderingHint = TextRenderingHint.AntiAlias;
                    using var brush = new SolidBrush(channel.LabelColor);
                    var stringFormat = new StringFormat();
                    var layoutRectangle = new RectangleF(
                        channel.Bounds.Left + channel.LabelMargins.Left,
                        channel.Bounds.Top + channel.LabelMargins.Top,
                        channel.Bounds.Width - channel.LabelMargins.Left - channel.LabelMargins.Right,
                        channel.Bounds.Height - channel.LabelMargins.Top - channel.LabelMargins.Bottom);
                    switch (channel.LabelAlignment)
                    {
                        case ContentAlignment.TopLeft:
                            stringFormat.Alignment = StringAlignment.Near;
                            stringFormat.LineAlignment = StringAlignment.Near;
                            break;
                        case ContentAlignment.TopCenter:
                            stringFormat.Alignment = StringAlignment.Center;
                            stringFormat.LineAlignment = StringAlignment.Near;
                            break;
                        case ContentAlignment.TopRight:
                            stringFormat.Alignment = StringAlignment.Far;
                            stringFormat.LineAlignment = StringAlignment.Near;
                            break;
                        case ContentAlignment.MiddleLeft:
                            stringFormat.Alignment = StringAlignment.Near;
                            stringFormat.LineAlignment = StringAlignment.Center;
                            break;
                        case ContentAlignment.MiddleCenter:
                            stringFormat.Alignment = StringAlignment.Center;
                            stringFormat.LineAlignment = StringAlignment.Center;
                            break;
                        case ContentAlignment.MiddleRight:
                            stringFormat.Alignment = StringAlignment.Far;
                            stringFormat.LineAlignment = StringAlignment.Center;
                            break;
                        case ContentAlignment.BottomLeft:
                            stringFormat.Alignment = StringAlignment.Near;
                            stringFormat.LineAlignment = StringAlignment.Far;
                            break;
                        case ContentAlignment.BottomCenter:
                            stringFormat.Alignment = StringAlignment.Center;
                            stringFormat.LineAlignment = StringAlignment.Far;
                            break;
                        case ContentAlignment.BottomRight:
                            stringFormat.Alignment = StringAlignment.Far;
                            stringFormat.LineAlignment = StringAlignment.Far;
                            break;
                        default:
                            throw new ArgumentOutOfRangeException();
                    }

                    g.DrawString(channel.Label, channel.LabelFont, brush, layoutRectangle, stringFormat);
                }
            }
        }

        private static void RenderWave(SKCanvas g, Channel channel, int triggerPoint, SKPaint linePaint,
            SKPaint fillPaint, SKPath path, SKPath fillPath, double fillBase)
        {
            // And the initial sample index
            var leftmostSampleIndex = triggerPoint - channel.ViewWidthInSamples / 2;

            float xOffset = channel.Bounds.Left;
            float xScale = (float) channel.Bounds.Width / channel.ViewWidthInSamples;
            float yOffset = channel.Bounds.Top + channel.Bounds.Height * 0.5f;
            float yScale = -channel.Bounds.Height * 0.5f;
            path.Rewind();
            for (var i = 0; i < channel.ViewWidthInSamples; ++i)
            {
                var sampleValue = channel.GetSample(leftmostSampleIndex + i, false);
                var x = xOffset + i * xScale;
                var y = yOffset + sampleValue * yScale;
                if (channel.Clip)
                {
                    y = Math.Min(Math.Max(y, channel.Bounds.Top), channel.Bounds.Bottom);
                }
                if (i == 0)
                {
                    path.MoveTo(x, y);
                }
                else
                {
                    path.LineTo(x, y);
                }
            }

            // Then draw them all in one go...
            // Draw the fill "under" the line
            if (fillPaint != null)
            {
                // We need to add points to complete the path
                // We compute the Y position of this line. -0.5 scales -1..1 to bottom..top.
                var baseY = (float)(yOffset + channel.Bounds.Height * -0.5 * fillBase);
                fillPath.Rewind();
                fillPath.AddPath(path);
                fillPath.LineTo(channel.Bounds.Right, baseY);
                fillPath.LineTo(channel.Bounds.Left, baseY);
                g.DrawPath(fillPath, fillPaint);
            }

            if (linePaint != null)
            {
                g.DrawPath(path, linePaint);
            }
        }

        /// <summary>
        /// Version for rendering a single frame for previewing
        /// </summary>
        public Bitmap RenderFrame(float position = 0)
        {
            var frameIndex = _channels.Count > 0
                ? (int) (position * _channels.Max(c => c.SampleCount) * FramesPerSecond / SamplingRate)
                : 0;
            Bitmap bitmap = null;
            Render(frameIndex, frameIndex + 1, (bm, _) =>
            {
                bitmap = bm.ToBitmap();
            }, 1);
            return bitmap;
        }
    }
}
