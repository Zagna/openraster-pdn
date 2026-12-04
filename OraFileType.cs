using PaintDotNet;
using PaintDotNet.FileTypes;
using PaintDotNet.Imaging;
using PaintDotNet.Rendering;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml;

namespace OpenRasterFileType {

    internal static class Modes {
        internal static readonly Dictionary<LayerBlendMode, string> PDN = new() {
            { LayerBlendMode.Normal, "svg:src-over" },
            { LayerBlendMode.Multiply, "svg:multiply" },
            { LayerBlendMode.Additive, "svg:plus" },
            { LayerBlendMode.ColorBurn, "svg:color-burn" },
            { LayerBlendMode.ColorDodge, "svg:color-dodge" },
            { LayerBlendMode.Reflect, "pdn:reflect" },
            { LayerBlendMode.Glow, "pdn:glow" },
            { LayerBlendMode.Overlay, "svg:overlay" },
            { LayerBlendMode.Difference, "svg:difference" },
            { LayerBlendMode.Negation, "pdn:negation" },
            { LayerBlendMode.Lighten, "svg:lighten" },
            { LayerBlendMode.Darken, "svg:darken" },
            { LayerBlendMode.Screen, "svg:screen" },
            { LayerBlendMode.Xor, "svg:xor" },
        };

        internal static readonly Dictionary<string, LayerBlendMode> SVG = PDN.ToDictionary(x => x.Value, x => x.Key); 
    }

    public class OraFileType(IFileTypeHost host) : FileType(host, "OpenRaster", FileTypeOptions.Create() with {
            LoadExtensions = [".ora"],
            SaveExtensions = [".ora"],
            SupportsSavingLayers = true
        }) {
        
        protected override IFileTypeLoader OnCreateLoader() => new Loader(this);

        protected override IFileTypeSaver OnCreateSaver() => new Saver(this);

    }

    internal class Loader(OraFileType fileType) : FileTypeLoader(fileType) {
        protected override IFileTypeDocument OnLoad(IFileTypeLoadContext context) {
            using ZipArchive file = new(context.Input, ZipArchiveMode.Read);
            try {
                using StreamReader reader = new(file.GetEntry("mimetype").Open());
                string mimetype = reader.ReadToEnd();
                if (!mimetype.Equals("image/openraster", StringComparison.Ordinal)) {
                    throw new FormatException("Incorrect mimetype: " + mimetype);
                }
            }
            catch (NullReferenceException) {
                throw new FormatException("No mimetype found in OpenRaster file");
            }
            
            XmlDocument stackXml = new();
            try {
                using Stream stackFile = file.GetEntry("stack.xml").Open();
                stackXml.Load(stackFile);
            }
            catch (NullReferenceException) {
                throw new FormatException("No 'stack.xml' found in OpenRaster file");
            }
            catch (XmlException) {
                throw new FormatException("Invalid XML file");
            }

            XmlElement imageElement = stackXml.DocumentElement;
            int width = int.Parse(imageElement.GetAttribute("w"), CultureInfo.InvariantCulture);
            int height = int.Parse(imageElement.GetAttribute("h"), CultureInfo.InvariantCulture);

            IFileTypeDocument document = context.Factory.CreateDocument(new(width, height), PixelFormats.Bgra32);
            document.Resolution = new(
                double.Parse(GetAttribute(imageElement, "xres", "72"), CultureInfo.InvariantCulture), 
                double.Parse(GetAttribute(imageElement, "yres", "72"), CultureInfo.InvariantCulture), 
                MeasurementUnit.Inch
            );
            
            XmlNodeList stackElements = stackXml.GetElementsByTagName("stack");

            if (stackElements.Count == 0) {
                throw new FormatException("No stack found in 'stack.xml'");
            }

            XmlElement stackElement = (XmlElement)stackElements[0];
            XmlNodeList layerElements = stackElement.GetElementsByTagName("layer");

            if (layerElements.Count == 0) {
                throw new FormatException("No layers found in OpenRaster file");
            }

            IImagingFactory imagingFactory = Services.GetService<IImagingFactory>();

            for (int i = layerElements.Count - 1; i >= 0; i--) { // The last layer in the list is the background so load in reverse
                XmlElement layerElement = (XmlElement)layerElements[i];
                int x = int.Parse(GetAttribute(layerElement, "x", "0"), CultureInfo.InvariantCulture);
                int y = int.Parse(GetAttribute(layerElement, "y", "0"), CultureInfo.InvariantCulture);

                Point2Int32 offset = new(x, y);

                using MemoryStream layerStream = new();
                if (!layerElement.HasAttribute("src")) {
                    throw new FormatException("Missing src attribute");
                }
                try {
                    using Stream layerFile = file.GetEntry(layerElement.GetAttribute("src")).Open();
                    layerFile.CopyTo(layerStream); 
                }
                catch (Exception) {
                    throw new FormatException("Missing layer file");
                }

                using IBitmapDecoder decoder = imagingFactory.CreateDecoder(layerStream);
                using IFileTypeBitmapLayer bitmapLayer = document.CreateBitmapLayer();
                using IBitmapSource decoded = imagingFactory.CreateFormatConvertedBitmap(decoder.Frames[0], bitmapLayer.PixelFormat);

                RectInt32 canvasRect = new(Point2Int32.Zero, bitmapLayer.Size);
                RectInt32 layerRect = new(offset, decoded.Size);
                RectInt32 intersect = RectInt32.Intersect(canvasRect, layerRect);

                if (!intersect.IsEmpty) {
                    RectInt32 srcRect = new(intersect.X - offset.X, intersect.Y - offset.Y, intersect.Width, intersect.Height);
                    using IBitmapSource clipped = srcRect.Size == decoded.Size
                        ? decoded
                        : imagingFactory.CreateBitmapClipper(decoded, srcRect);
                    bitmapLayer.GetBitmap().WriteSource(intersect.Location, clipped);
                }

                int layerNum = layerElements.Count - 1 - i;
                bitmapLayer.Name = GetAttribute(layerElement, "name", $"Layer {layerNum}");
                bitmapLayer.Opacity = float.Parse(GetAttribute(layerElement, "opacity", "1"), CultureInfo.InvariantCulture);
                bitmapLayer.Visible = GetAttribute(layerElement, "visibility", "visible") == "visible";

                XmlElement parentElement = (XmlElement)layerElement.ParentNode;
                float parentOpacity = float.Parse(GetAttribute(parentElement, "opacity", "1"), CultureInfo.InvariantCulture);
                if (parentOpacity != 1) bitmapLayer.Opacity *= parentOpacity;
                bool parentVisible = GetAttribute(parentElement, "visibility", "visible") == "visible";
                if (!parentVisible && parentVisible != bitmapLayer.Visible) bitmapLayer.Visible = parentVisible;

                string compOp = GetAttribute(layerElement, "composite-op", "svg:src-over");

                if (compOp.Contains(':') && !compOp.StartsWith("svg:")) {
                    string[] split = compOp.Split(':');
                    if (split.Length == 2) {
                        compOp = "pdn:" + split[1];
                    }
                }

                if (Modes.SVG.TryGetValue(compOp, out LayerBlendMode value)) {
                    bitmapLayer.BlendMode = value;
                }

                document.Layers.Insert(layerNum, bitmapLayer);
            }
            return document;
        }

        private static string GetAttribute(XmlElement element, string attribute, string defValue) {
            return element.HasAttribute(attribute) ? element.GetAttribute(attribute) : defValue;
        }
    }

    internal class Saver(OraFileType fileType) : FileTypeSaver(fileType) {

        private readonly OraFileType fileType = fileType;

        private const int thumbMaxSize = 256;

        /// <summary>
        /// Base64 representation of a .zip file containing an uncompressed file called "mimetype" with the content "image/openraster"
        /// </summary>
        private readonly string mimeTypeZip = "UEsDBBQAAAAAAAAAIQDHmvCMEAAAABAAAAAIAAAAbWltZXR5cGVpbWFnZS9vcGVucmFzdGVyUEsBAhQDFAAAAAAAAAAhAMea8IwQAAAAEAAAAAgAAAAAAAAAAAAAAKSBAAAAAG1pbWV0eXBlUEsFBgAAAAABAAEANgAAADYAAAAAAA==";

        protected override void OnSave(IFileTypeSaveContext context) {
            ArgumentNullException.ThrowIfNull(context.Document);
            ArgumentNullException.ThrowIfNull(context.Output);

            context.Output.Write(Convert.FromBase64String(mimeTypeZip));

            using ZipArchive archive = new(context.Output, ZipArchiveMode.Update, true);
            using IFileTypeCompositeBitmap<ColorBgra32> compositeBitmap = context.Document.GetCompositeBitmap<ColorBgra32>();
            IImagingFactory imagingFactory = Services.GetService<IImagingFactory>();

            RectInt32 bounds = compositeBitmap.Bounds();
            using Stream mergeStream = archive.CreateEntry("mergedimage.png").Open();
            WritePNG(mergeStream, compositeBitmap);

            using Stream thumbStream = archive.CreateEntry("Thumbnails/thumbnail.png").Open();
            using IBitmapSource thumb = imagingFactory.CreateBitmapScaler(compositeBitmap, GetThumbDimensions(context.Document.Size.Width, context.Document.Size.Height), BitmapInterpolationMode2.HighQualityCubic);
            WritePNG(thumbStream, thumb);
            
            Point[] points = new Point[context.Document.Layers.Count];
            for (int i = context.Document.Layers.Count - 1; i >= 0; i--) {
                using IReadOnlyFileTypeLayer layer = context.Document.Layers[i];
                using IFileTypeBitmapSource layerBitmap = layer.GetBitmap();
                using Stream pngStream = archive.CreateEntry("data/layer" + i.ToString(CultureInfo.InvariantCulture) + ".png").Open();

                points[i] = Point.Empty;
                RectInt32 layerBounds = GetBounds(layerBitmap, context.Document.PixelFormat);
                if (layerBounds != bounds) {
                    points[i] = new Point(layerBounds.X, layerBounds.Y);
                    using IBitmapSource clipped = imagingFactory.CreateBitmapClipper(layerBitmap, layerBounds);
                    WritePNG(pngStream, clipped);
                }
                else {
                    WritePNG(pngStream, layerBitmap);
                }
            }

            using Stream stackStream = archive.CreateEntry("stack.xml").Open();
            GetLayerXmlData(stackStream, context.Document, points);
        }

        private static unsafe RectInt32 GetBounds(IFileTypeBitmapSource bitmap, PixelFormat format) {
            int top = 0, right = bitmap.Size.Width, bottom = 0, left = 0;

            using IFileTypeBitmapLock layerLock = bitmap.Lock();

            IPixelFormatInfo formatInfo = format.GetInfo();
            if ((formatInfo.BitsPerPixel % 8) != 0) {
                throw new FormatException("Only pixel formats that are comprised of whole bytes are supported");
            }

            int bytesPerPixel = formatInfo.BitsPerPixel / 8;
            int bytesPerRow = checked(bytesPerPixel * bitmap.Size.Width);

            top: for (int y = bitmap.Size.Height - 1; y >= 0; y--) {
                byte* pRow = (byte*)BitmapUtil.GetRowPointer(layerLock.Buffer, layerLock.BufferStride, y);
                Span<ColorBgra32> rowSpan = new(pRow, bytesPerRow);
                for (int x = 0; x < rowSpan.Length / bytesPerPixel; ++x) {
                    if (rowSpan[x].A > 0) {
                        top = y;
                        break top;
                    }
                }
            }

            bottom: for (int y = 0; y <= top; y++) {
                byte* pRow = (byte*)BitmapUtil.GetRowPointer(layerLock.Buffer, layerLock.BufferStride, y);
                Span<ColorBgra32> rowSpan = new(pRow, bytesPerRow);
                for (int x = 0; x < rowSpan.Length / bytesPerPixel; ++x) {
                    if (rowSpan[x].A > 0) {
                        bottom = y;
                        break bottom;
                    }
                }
            }

            for (int y = bottom; y <= top; y++) {
                byte* pRow = (byte*)BitmapUtil.GetRowPointer(layerLock.Buffer, layerLock.BufferStride, y);
                Span<ColorBgra32> rowSpan = new(pRow, bytesPerRow);
                for (int x = 0; x < rowSpan.Length / bytesPerPixel; ++x) {
                    if (rowSpan[x].A > 0) {
                        left = x > left ? x : left;
                        right = x < right ? x : right;
                    }
                }
            }

            return new RectInt32(right, bottom, left - right, top - bottom);
        }

        private void WritePNG(Stream stream, IBitmapSource bitmap) {
            IImagingFactory imagingFactory = Services.GetService<IImagingFactory>();
            using IBitmapEncoder encoder = imagingFactory.CreateEncoder(stream, containerFormat:ContainerFormats.Png);
            using IBitmapFrameEncode frame = encoder.CreateNewFrame();
            frame.SetSize(bitmap.Size);
            frame.WriteSource(bitmap);
            frame.Commit();
            encoder.Commit();
        }

        private static void GetLayerXmlData(Stream stackStream, IReadOnlyFileTypeDocument doc, Point[] points) {
            using XmlWriter writer = XmlWriter.Create(stackStream, new XmlWriterSettings() {
                Indent = true,
                OmitXmlDeclaration = false,
                ConformanceLevel = ConformanceLevel.Document,
                CloseOutput = false
            });

            writer.WriteStartDocument();

            writer.WriteStartElement("image");
            writer.WriteAttributeString("w", doc.Size.Width.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("h", doc.Size.Height.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("version", "0.0.3"); // mandatory
            writer.WriteAttributeString("xres", doc.Resolution.X.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("yres", doc.Resolution.Y.ToString(CultureInfo.InvariantCulture));

            writer.WriteStartElement("stack");
            writer.WriteAttributeString("name", "root");

            // ORA stores layers top to bottom
            for (int i = doc.Layers.Count - 1; i >= 0; i--) {
                writer.WriteStartElement("layer");

                writer.WriteAttributeString("name", doc.Layers[i].Name);
                writer.WriteAttributeString("opacity", doc.Layers[i].Opacity.ToString(CultureInfo.InvariantCulture));

                writer.WriteAttributeString("src", "data/layer" + i.ToString(CultureInfo.InvariantCulture) + ".png");
                writer.WriteAttributeString("visibility", doc.Layers[i].Visible ? "visible" : "hidden");

                writer.WriteAttributeString("x", points[i].X.ToString(CultureInfo.InvariantCulture));
                writer.WriteAttributeString("y", points[i].Y.ToString(CultureInfo.InvariantCulture));

                writer.WriteAttributeString("composite-op", Modes.PDN.TryGetValue(doc.Layers[i].BlendMode, out string value) ? value : "svg:src-over");

                writer.WriteEndElement();
            }

            writer.WriteEndElement(); // stack
            writer.WriteEndElement(); // image
            writer.WriteEndDocument();

            writer.Close();
        }

        private static Size GetThumbDimensions(int width, int height) {
            return width <= thumbMaxSize && height <= thumbMaxSize
                ? new Size(width, height)
                : width > height
                ? new Size(thumbMaxSize, (int)((double)height / width * thumbMaxSize))
                : new Size((int)((double)width / height * thumbMaxSize), thumbMaxSize);
        }
    }

    public class OraFileTypeFactory : IFileTypeFactory {
        public IFileType[] CreateFileTypes(IFileTypeHost host) => [new OraFileType(host)];
    }
}