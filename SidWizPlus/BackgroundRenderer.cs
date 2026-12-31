using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;

namespace SidWizPlus
{
    class BackgroundRenderer: IDisposable
    {
        public Image Image { get; }
        public Rectangle WaveArea { get; private set; }

        private readonly Graphics _graphics;
        private readonly List<Rectangle> _textObstacles = new List<Rectangle>();
        private readonly double _aspectRatio;
        private readonly int _width;
        private readonly int _height;

        public BackgroundRenderer(int width, int height, Color backgroundColor)
        {
            _width = width;
            _height = height;
            _aspectRatio = _width / (double) _height;

            Image = new Bitmap(_width, _height, PixelFormat.Format32bppArgb);
            WaveArea = new Rectangle(0, 0, _width, _height);
            _graphics = Graphics.FromImage(Image);
            // Fill it in
            using (var brush = new SolidBrush(backgroundColor))
            {
                _graphics.FillRectangle(brush, WaveArea);
            }
            _graphics.TextRenderingHint = TextRenderingHint.AntiAlias;
        }

        public void Dispose()
        {
            _graphics?.Dispose();
            Image?.Dispose();
        }


        public void Add(ImageInfo imageInfo)
        {
            int imageWidth = imageInfo.Image.Width;
            int imageHeight = imageInfo.Image.Height;
            // Compute size if stretching
            if (imageInfo.StretchToFit)
            {
                double imageAspectRatio = imageWidth / (double) imageHeight;
                if (imageAspectRatio > _aspectRatio)
                {
                    // Image has a wider aspect ratio
                    imageWidth = _width;
                    imageHeight = (int) Math.Round(_width / imageAspectRatio);
                }
                else
                {
                    imageHeight = _height;
                    imageWidth = (int) Math.Round(_height * imageAspectRatio);
                }
            }

            // Compute where to draw it
            var rect = AlignedRect(imageInfo.Alignment, _width, _height, imageWidth, imageHeight);
            var ia = new ImageAttributes();
            if (imageInfo.StretchToFit)
            {
                // Make sure stretched images don't have fuzzy edges
                ia.SetWrapMode(WrapMode.TileFlipXY);
            }
            // Apply any alpha
            if (imageInfo.Alpha < 1.0)
            {
                ia.SetColorMatrix(new ColorMatrix {Matrix33 = imageInfo.Alpha});
            }
            _graphics.DrawImage(imageInfo.Image, rect, 0, 0, imageInfo.Image.Width, imageInfo.Image.Height, GraphicsUnit.Pixel, ia);
            if (!imageInfo.StretchToFit && imageInfo.Alpha > 0)
            {
                _textObstacles.Add(rect);
            }

            // Apply constriction
            Constrain(rect, imageInfo.ConstrainWaves);
        }

        public void Add(TextInfo textInfo)
        {
            using var font = new Font(textInfo.FontName, textInfo.FontSize, textInfo.FontStyle);
            // Measure it
            var size = _graphics.MeasureString(textInfo.Text, font, new SizeF(_width, _height));
            // Draw it
            var rect = AlignedRect(textInfo.Alignment, _width, _height, (int) Math.Ceiling(size.Width),
                (int) Math.Ceiling(size.Height));
            using (var brush = new SolidBrush(textInfo.Color))
            {
                if (textInfo.Alignment == ContentAlignment.BottomLeft && _textObstacles.Count > 0)
                {
                    rect = DrawBottomLeftTextAroundImages(textInfo.Text, font, brush);
                }
                else
                {
                    _graphics.DrawString(textInfo.Text, font, brush, rect, new StringFormat
                    {
                        Alignment = textInfo.Alignment switch
                        {
                            ContentAlignment.BottomCenter or ContentAlignment.MiddleCenter or ContentAlignment.TopCenter => StringAlignment.Center,
                            ContentAlignment.BottomLeft or ContentAlignment.MiddleLeft or ContentAlignment.TopLeft => StringAlignment.Near,
                            _ => StringAlignment.Far,
                        }
                    });
                }
            }

            // Apply constriction
            Constrain(rect, textInfo.ConstrainWaves);
        }

        private Rectangle DrawBottomLeftTextAroundImages(string text, Font font, Brush brush)
        {
            var lineHeight = (float)Math.Ceiling(font.GetHeight(_graphics));
            var maxLineCount = (int)(_height / lineHeight);
            var lines = WrapTextBottomUp(text, font, lineHeight, maxLineCount);

            if (lines != null)
            {
                for (var i = 0; i < lines.Count; ++i)
                {
                    var y = _height - (i + 1) * lineHeight;
                    var lineBounds = new RectangleF(0, y, GetAvailableTextWidth(y, lineHeight), lineHeight);
                    if (lineBounds.Width > 0 && lines[i].Length > 0)
                    {
                        _graphics.DrawString(lines[i], font, brush, lineBounds, new StringFormat
                        {
                            Alignment = StringAlignment.Near,
                            LineAlignment = StringAlignment.Near,
                            FormatFlags = StringFormatFlags.NoWrap
                        });
                    }
                }

                return new Rectangle(0, _height - lines.Count * (int)lineHeight, _width,
                    lines.Count * (int)lineHeight);
            }

            var size = _graphics.MeasureString(text, font, new SizeF(_width, _height));
            var fallbackBounds = AlignedRect(ContentAlignment.BottomLeft, _width, _height,
                (int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height));
            _graphics.DrawString(text, font, brush, new RectangleF(0, 0, _width, _height), new StringFormat
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Far
            });
            return fallbackBounds;
        }

        private List<string> WrapTextBottomUp(string text, Font font, float lineHeight, int maxLineCount)
        {
            var lines = new List<string>();
            var lineParagraphs = new List<int>();
            var paragraphs = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

            for (var paragraphIndex = paragraphs.Length - 1; paragraphIndex >= 0; --paragraphIndex)
            {
                var words = paragraphs[paragraphIndex].Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length == 0)
                {
                    if (lines.Count == maxLineCount)
                    {
                        return null;
                    }

                    lines.Add("");
                    lineParagraphs.Add(paragraphIndex);
                    continue;
                }

                var wordIndex = words.Length - 1;
                while (wordIndex >= 0)
                {
                    if (lines.Count == maxLineCount)
                    {
                        return null;
                    }

                    var y = _height - (lines.Count + 1) * lineHeight;
                    var availableWidth = GetAvailableTextWidth(y, lineHeight);
                    var line = "";
                    while (wordIndex >= 0)
                    {
                        var word = words[wordIndex];
                        var candidate = line.Length == 0 ? word : word + " " + line;
                        if (_graphics.MeasureString(candidate, font).Width <= availableWidth)
                        {
                            line = candidate;
                            --wordIndex;
                            continue;
                        }

                        if (line.Length > 0)
                        {
                            break;
                        }

                        var splitAt = 0;
                        while (splitAt < word.Length &&
                               _graphics.MeasureString(word.Substring(splitAt), font).Width > availableWidth)
                        {
                            ++splitAt;
                        }

                        if (splitAt == word.Length)
                        {
                            return null;
                        }

                        line = word.Substring(splitAt);
                        words[wordIndex] = word.Substring(0, splitAt);
                        if (words[wordIndex].Length == 0)
                        {
                            --wordIndex;
                        }

                        break;
                    }

                    lines.Add(line);
                    lineParagraphs.Add(paragraphIndex);
                }
            }

            for (var lineIndex = lines.Count - 1; lineIndex > 0; --lineIndex)
            {
                if (lineParagraphs[lineIndex] != lineParagraphs[lineIndex - 1])
                {
                    continue;
                }

                var upperY = _height - (lineIndex + 1) * lineHeight;
                var lowerY = _height - lineIndex * lineHeight;
                var upperWidth = GetAvailableTextWidth(upperY, lineHeight);
                var lowerWidth = GetAvailableTextWidth(lowerY, lineHeight);
                while (true)
                {
                    var lowerWords = lines[lineIndex - 1].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (lowerWords.Length < 2)
                    {
                        break;
                    }

                    var upperLine = lines[lineIndex] + " " + lowerWords[0];
                    var lowerLine = string.Join(" ", lowerWords, 1, lowerWords.Length - 1);
                    if (_graphics.MeasureString(upperLine, font).Width > upperWidth ||
                        _graphics.MeasureString(lowerLine, font).Width > lowerWidth)
                    {
                        break;
                    }

                    lines[lineIndex] = upperLine;
                    lines[lineIndex - 1] = lowerLine;
                }
            }

            return lines;
        }

        private float GetAvailableTextWidth(float y, float lineHeight)
        {
            var availableWidth = (float)_width;
            foreach (var obstacle in _textObstacles)
            {
                if (obstacle.Top < y + lineHeight && obstacle.Bottom > y)
                {
                    availableWidth = Math.Min(availableWidth, obstacle.Left);
                }
            }

            return availableWidth;
        }

        private Rectangle AlignedRect(ContentAlignment alignment, int width, int height, int imageWidth, int imageHeight)
        {
            return alignment switch
            {
                ContentAlignment.TopLeft => new Rectangle(0, 0, imageWidth, imageHeight),
                ContentAlignment.TopCenter => new Rectangle((width - imageWidth) / 2, 0, imageWidth, imageHeight),
                ContentAlignment.TopRight => new Rectangle(width - imageWidth, 0, imageWidth, imageHeight),
                ContentAlignment.MiddleLeft => new Rectangle(0, (height - imageHeight) / 2, imageWidth, imageHeight),
                ContentAlignment.MiddleCenter => new Rectangle((width - imageWidth) / 2, (height - imageHeight) / 2, imageWidth, imageHeight),
                ContentAlignment.MiddleRight => new Rectangle(width - imageWidth, (height - imageHeight) / 2, imageWidth, imageHeight),
                ContentAlignment.BottomLeft => new Rectangle(0, height - imageHeight, imageWidth, imageHeight),
                ContentAlignment.BottomCenter => new Rectangle((width - imageWidth) / 2, height - imageHeight, imageWidth, imageHeight),
                ContentAlignment.BottomRight => new Rectangle(width - imageWidth, height - imageHeight, imageWidth, imageHeight),
                _ => throw new Exception("Unhandled enum value " + alignment),
            };
        }

        private void Constrain(Rectangle source, DockStyle dockStyle)
        {
            var result = WaveArea;
            switch (dockStyle)
            {
                case DockStyle.Top:
                    result.Y += source.Height;
                    result.Height -= source.Height;
                    break;
                case DockStyle.Bottom:
                    result.Height -= source.Height;
                    break;
                case DockStyle.Left:
                    result.X += source.Width;
                    result.Width -= source.Width;
                    break;
                case DockStyle.Right:
                    result.Width -= source.Width;
                    break;
            }

            WaveArea = result;
        }

    }
}
