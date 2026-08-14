using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace IconBuilder
{
    internal static class Program
    {
        private static readonly int[] Sizes = { 256, 128, 64, 48, 32, 24, 16 };

        /// <summary>
        /// 把带 alpha 的生图 PNG 转成包含多种原生尺寸的 PNG-compressed ICO。
        /// 每个尺寸都从原图高质量重采样，避免 Windows 托盘临时缩放造成边缘发糊。
        /// </summary>
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length != 2)
            {
                Console.Error.WriteLine("用法: IconBuilder <input.png> <output.ico>");
                return 2;
            }

            try
            {
                string inputPath = Path.GetFullPath(args[0]);
                string outputPath = Path.GetFullPath(args[1]);
                BitmapSource source = LoadBitmap(inputPath);
                List<byte[]> frames = new List<byte[]>();
                foreach (int size in Sizes)
                    frames.Add(RenderPng(source, size));
                WriteIcon(outputPath, frames);
                Console.WriteLine(outputPath);
                return 0;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception.ToString());
                return 1;
            }
        }

        private static BitmapSource LoadBitmap(string path)
        {
            using (FileStream stream = File.OpenRead(path))
            {
                BitmapDecoder decoder = BitmapDecoder.Create(
                    stream,
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);
                BitmapFrame frame = decoder.Frames[0];
                frame.Freeze();
                return frame;
            }
        }

        private static byte[] RenderPng(BitmapSource source, int size)
        {
            DrawingVisual visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
            using (DrawingContext drawing = visual.RenderOpen())
            {
                double sourceAspect = source.PixelWidth / (double)source.PixelHeight;
                double width = size;
                double height = size;
                if (sourceAspect > 1)
                    height = size / sourceAspect;
                else if (sourceAspect < 1)
                    width = size * sourceAspect;
                drawing.DrawImage(source, new Rect((size - width) / 2, (size - height) / 2, width, height));
            }

            RenderTargetBitmap target = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);
            PngBitmapEncoder encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(target));
            using (MemoryStream output = new MemoryStream())
            {
                encoder.Save(output);
                return output.ToArray();
            }
        }

        private static void WriteIcon(string outputPath, IList<byte[]> frames)
        {
            string directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            int directorySize = 6 + frames.Count * 16;
            int offset = directorySize;
            using (FileStream stream = File.Create(outputPath))
            using (BinaryWriter writer = new BinaryWriter(stream))
            {
                writer.Write((ushort)0);
                writer.Write((ushort)1);
                writer.Write((ushort)frames.Count);

                for (int index = 0; index < frames.Count; index++)
                {
                    int size = Sizes[index];
                    writer.Write((byte)(size == 256 ? 0 : size));
                    writer.Write((byte)(size == 256 ? 0 : size));
                    writer.Write((byte)0);
                    writer.Write((byte)0);
                    writer.Write((ushort)1);
                    writer.Write((ushort)32);
                    writer.Write((uint)frames[index].Length);
                    writer.Write((uint)offset);
                    offset += frames[index].Length;
                }

                foreach (byte[] frame in frames)
                    writer.Write(frame);
            }
        }
    }
}
