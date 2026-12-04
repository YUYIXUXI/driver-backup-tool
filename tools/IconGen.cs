using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

// 生成多尺寸 PNG 压缩格式的 ICO 图标（16~256 像素）。
internal static class IconGen
{
    private static void Main(string[] args)
    {
        string output = args.Length > 0 ? args[0] : "icon.ico";
        int[] sizes = new int[] { 16, 24, 32, 48, 64, 128, 256 };

        List<byte[]> pngs = new List<byte[]>();
        foreach (int size in sizes)
        {
            using (Bitmap bitmap = Draw(size))
            {
                using (MemoryStream stream = new MemoryStream())
                {
                    bitmap.Save(stream, ImageFormat.Png);
                    pngs.Add(stream.ToArray());
                }
            }
        }

        using (FileStream file = new FileStream(output, FileMode.Create, FileAccess.Write))
        using (BinaryWriter writer = new BinaryWriter(file))
        {
            writer.Write((short)0);            // reserved
            writer.Write((short)1);            // type = icon
            writer.Write((short)sizes.Length); // image count

            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                int size = sizes[i];
                writer.Write((byte)(size >= 256 ? 0 : size)); // width
                writer.Write((byte)(size >= 256 ? 0 : size)); // height
                writer.Write((byte)0);                        // palette colors
                writer.Write((byte)0);                        // reserved
                writer.Write((short)1);                       // color planes
                writer.Write((short)32);                      // bits per pixel
                writer.Write(pngs[i].Length);
                writer.Write(offset);
                offset += pngs[i].Length;
            }

            foreach (byte[] png in pngs)
            {
                writer.Write(png);
            }
        }

        Console.WriteLine("Icon written: " + Path.GetFullPath(output));
    }

    private static Bitmap Draw(int size)
    {
        Bitmap bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            float s = size;

            // 圆角方形渐变背景
            using (GraphicsPath path = RoundedRect(0, 0, s, s, s * 0.22f))
            using (LinearGradientBrush brush = new LinearGradientBrush(
                new RectangleF(0, 0, s, s),
                Color.FromArgb(58, 124, 232),
                Color.FromArgb(22, 66, 150),
                90f))
            {
                g.FillPath(brush, path);
            }

            // 顶部高光
            using (GraphicsPath gloss = RoundedRect(s * 0.06f, s * 0.05f, s * 0.88f, s * 0.38f, s * 0.14f))
            using (SolidBrush brush = new SolidBrush(Color.FromArgb(28, 255, 255, 255)))
            {
                g.FillPath(brush, gloss);
            }

            // 向下的备份箭头
            float shaftLeft = s * 0.455f;
            float shaftRight = s * 0.545f;
            float shaftTop = s * 0.15f;
            float shaftBottom = s * 0.43f;

            using (SolidBrush white = new SolidBrush(Color.FromArgb(245, 255, 255, 255)))
            {
                g.FillRectangle(white, shaftLeft, shaftTop, shaftRight - shaftLeft, shaftBottom - shaftTop);

                PointF[] head = new PointF[]
                {
                    new PointF(s * 0.36f, s * 0.40f),
                    new PointF(s * 0.64f, s * 0.40f),
                    new PointF(s * 0.50f, s * 0.55f)
                };
                g.FillPolygon(white, head);
            }

            // 硬盘主体
            float bodyLeft = s * 0.14f;
            float bodyTop = s * 0.54f;
            float bodyWidth = s * 0.72f;
            float bodyHeight = s * 0.27f;
            using (GraphicsPath body = RoundedRect(bodyLeft, bodyTop, bodyWidth, bodyHeight, s * 0.07f))
            using (SolidBrush brush = new SolidBrush(Color.FromArgb(244, 255, 255, 255)))
            {
                g.FillPath(brush, body);
            }

            // 硬盘面板细线（顶部槽）
            using (SolidBrush brush = new SolidBrush(Color.FromArgb(190, 30, 74, 160)))
            {
                g.FillRectangle(brush, bodyLeft + s * 0.09f, bodyTop + s * 0.07f,
                    bodyWidth * 0.46f, s * 0.035f);
            }

            // 状态指示灯
            Color led = size < 40 ? Color.FromArgb(40, 160, 90) : Color.FromArgb(38, 190, 110);
            using (SolidBrush brush = new SolidBrush(led))
            {
                float d = Math.Max(1.5f, s * 0.045f);
                g.FillEllipse(brush, bodyLeft + bodyWidth - s * 0.15f,
                    bodyTop + s * 0.075f, d, d);
            }

            // 底部装饰条（备份的“分层”意象）
            using (SolidBrush brush = new SolidBrush(Color.FromArgb(70, 255, 255, 255)))
            {
                g.FillRectangle(brush, bodyLeft + s * 0.09f, bodyTop + bodyHeight * 0.60f,
                    bodyWidth * 0.72f, s * 0.012f);
            }
        }

        return bitmap;
    }

    private static GraphicsPath RoundedRect(float left, float top, float width, float height, float radius)
    {
        float diameter = Math.Min(radius * 2, Math.Min(width, height));
        GraphicsPath path = new GraphicsPath();
        path.AddArc(left, top, diameter, diameter, 180, 90);
        path.AddArc(left + width - diameter, top, diameter, diameter, 270, 90);
        path.AddArc(left + width - diameter, top + height - diameter, diameter, diameter, 0, 90);
        path.AddArc(left, top + height - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}
