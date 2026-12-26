using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Rbx2Source.Export
{
    // Writes a GTA V (Legacy, PC) static prop in CodeWalker's XML form: <name>.ydr.xml, its textures as DDS files in <name>/,
    // and <name>.ytyp.xml, which defines the prop's archetype. CodeWalker's RPF Explorer (Import XML) turns both into the
    // game's binary files. Avatars and bundles are exported as add-on peds instead (GtaVPed.cs).
    public static class GtaVExporter
    {
        private const int MaxVertices = 65535;
        private const int MaxTextureSize = 2048;
        private const float LodDistance = 500;

        private sealed class Geometry
        {
            public int Shader;
            public readonly List<string> Vertices = new List<string>();
            public readonly List<int> Indices = new List<int>();
            public readonly Dictionary<string, int> Lookup = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Box Bounds = new Box();
        }

        private sealed class Box
        {
            public readonly float[] Min = { float.MaxValue, float.MaxValue, float.MaxValue };
            public readonly float[] Max = { float.MinValue, float.MinValue, float.MinValue };

            public void Add(float[] p)
            {
                for (int a = 0; a < 3; a++)
                {
                    Min[a] = Math.Min(Min[a], p[a]);
                    Max[a] = Math.Max(Max[a], p[a]);
                }
            }

            public float[] Centre => new[] { (Min[0] + Max[0]) / 2, (Min[1] + Max[1]) / 2, (Min[2] + Max[2]) / 2 };

            public float Radius => (float)Math.Sqrt(Enumerable.Range(0, 3).Sum(a => Math.Pow((Max[a] - Min[a]) / 2, 2)));
        }

        // Lower-case letters, digits and underscores: GTA hashes names case-insensitively.
        public static string AssetName(string name)
        {
            string safe = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9_]+", "_").Trim('_');
            if (safe.Length > 40)
                safe = safe.Substring(0, 40).TrimEnd('_');
            return "rbx_" + (safe.Length == 0 ? "model" : safe);
        }

        // Returns the .ydr.xml file's name.
        public static string Export(ExportScene scene, Dictionary<string, string> textures, string folder, string name,
            IProgress<string> progress, CancellationToken cancellation)
        {
            WavefrontModel model = scene.Model;
            if (scene.Face != null)
                SourceExporter.BakeDefaultExpression(model, scene.Face);
            if (model.Triangles.Count == 0)
                throw new InvalidDataException("There is nothing to export.");
            string asset = AssetName(name);
            string textureFolder = Path.Combine(folder, asset);
            Directory.CreateDirectory(textureFolder);
            progress?.Report("Writing GTA V Legacy prop " + asset + " (" + model.Triangles.Count + " triangles)...");

            var textureXml = new StringBuilder();
            var shaderXml = new StringBuilder();
            var geometries = new List<Geometry>();
            var bounds = new Box();
            int shader = 0;
            foreach (var group in model.Triangles.GroupBy(t => t.Material))
            {
                cancellation.ThrowIfCancellationRequested();
                ObjMaterial material = model.Materials[group.Key];
                string texture = asset + "_" + shader;
                string source = null;
                if (textures.TryGetValue(group.Key, out string relative))
                    source = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
                else if (material.Texture != null)
                    throw new InvalidDataException("Missing downloaded texture for " + group.Key);
                string alpha = WriteTexture(source, material, Path.Combine(textureFolder, texture + ".dds"),
                    out int width, out int height, out int levels);

                textureXml.Append("   <Item>\n")
                    .Append("    <Name>").Append(texture).Append("</Name>\n")
                    .Append("    <Unk32 value=\"128\" />\n")
                    .Append("    <Usage>DIFFUSE</Usage>\n")
                    .Append("    <UsageFlags>0</UsageFlags>\n")
                    .Append("    <ExtraFlags value=\"0\" />\n")
                    .Append("    <Width value=\"").Append(width).Append("\" />\n")
                    .Append("    <Height value=\"").Append(height).Append("\" />\n")
                    .Append("    <MipLevels value=\"").Append(levels).Append("\" />\n")
                    .Append("    <Format>D3DFMT_A8R8G8B8</Format>\n")
                    .Append("    <FileName>").Append(texture).Append(".dds</FileName>\n")
                    .Append("   </Item>\n");

                string shaderName = alpha == "BLEND" ? "alpha" : alpha == "MASK" ? "cutout" : "default";
                int bucket = alpha == "BLEND" ? 1 : alpha == "MASK" ? 3 : 0;
                shaderXml.Append("   <Item>\n")
                    .Append("    <Name>").Append(shaderName).Append("</Name>\n")
                    .Append("    <FileName>").Append(shaderName).Append(".sps</FileName>\n")
                    .Append("    <RenderBucket value=\"").Append(bucket).Append("\" />\n")
                    .Append("    <Parameters>\n")
                    .Append("     <Item name=\"DiffuseSampler\" type=\"Texture\">\n")
                    .Append("      <Name>").Append(texture).Append("</Name>\n")
                    .Append("     </Item>\n")
                    .Append("     <Item name=\"matMaterialColorScale\" type=\"Vector\" x=\"1\" y=\"0\" z=\"0\" w=\"1\" />\n")
                    .Append("     <Item name=\"HardAlphaBlend\" type=\"Vector\" x=\"1\" y=\"0\" z=\"0\" w=\"0\" />\n")
                    .Append("     <Item name=\"useTessellation\" type=\"Vector\" x=\"0\" y=\"0\" z=\"0\" w=\"0\" />\n")
                    .Append("    </Parameters>\n")
                    .Append("   </Item>\n");

                var geometry = new Geometry { Shader = shader };
                geometries.Add(geometry);
                foreach (ObjTriangle triangle in group)
                {
                    // A geometry's indices are 16-bit.
                    if (geometry.Vertices.Count > MaxVertices - 6)
                        geometries.Add(geometry = new Geometry { Shader = shader });
                    AddTriangle(geometry, scene, triangle, false, bounds);
                    if (material.DoubleSided)
                        AddTriangle(geometry, scene, triangle, true, bounds);
                }
                shader++;
            }

            var xml = new StringBuilder();
            xml.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<Drawable>\n")
                .Append(" <Name>").Append(asset).Append("</Name>\n");
            Vector(xml, " ", "BoundingSphereCenter", bounds.Centre);
            xml.Append(" <BoundingSphereRadius value=\"").Append(F(bounds.Radius)).Append("\" />\n");
            Vector(xml, " ", "BoundingBoxMin", bounds.Min);
            Vector(xml, " ", "BoundingBoxMax", bounds.Max);
            xml.Append(" <LodDistHigh value=\"9998\" />\n <LodDistMed value=\"9998\" />\n")
                .Append(" <LodDistLow value=\"9998\" />\n <LodDistVlow value=\"9998\" />\n")
                .Append(" <FlagsHigh value=\"1\" />\n <FlagsMed value=\"0\" />\n <FlagsLow value=\"0\" />\n <FlagsVlow value=\"0\" />\n")
                .Append(" <ShaderGroup>\n  <TextureDictionary>\n").Append(textureXml).Append("  </TextureDictionary>\n")
                .Append("  <Shaders>\n").Append(shaderXml).Append("  </Shaders>\n </ShaderGroup>\n")
                .Append(" <DrawableModelsHigh>\n  <Item>\n   <RenderMask value=\"255\" />\n   <Flags value=\"0\" />\n")
                .Append("   <HasSkin value=\"0\" />\n   <BoneIndex value=\"0\" />\n   <Unknown1 value=\"0\" />\n   <Geometries>\n");
            foreach (Geometry geometry in geometries)
            {
                xml.Append("    <Item>\n     <ShaderIndex value=\"").Append(geometry.Shader).Append("\" />\n");
                Vector4(xml, "     ", "BoundingBoxMin", geometry.Bounds.Min);
                Vector4(xml, "     ", "BoundingBoxMax", geometry.Bounds.Max);
                xml.Append("     <VertexBuffer>\n      <Flags value=\"0\" />\n      <Layout type=\"GTAV1\">\n")
                    .Append("       <Position />\n       <Normal />\n       <Colour0 />\n       <TexCoord0 />\n      </Layout>\n      <Data>\n");
                foreach (string vertex in geometry.Vertices)
                    xml.Append("       ").Append(vertex).Append('\n');
                xml.Append("      </Data>\n     </VertexBuffer>\n     <IndexBuffer>\n      <Data>\n");
                for (int i = 0; i < geometry.Indices.Count; i += 24)
                    xml.Append("       ").Append(string.Join(" ", geometry.Indices.Skip(i).Take(24))).Append('\n');
                xml.Append("      </Data>\n     </IndexBuffer>\n    </Item>\n");
            }
            xml.Append("   </Geometries>\n  </Item>\n </DrawableModelsHigh>\n</Drawable>\n");

            string file = asset + ".ydr.xml";
            File.WriteAllText(Path.Combine(folder, file), xml.ToString(), new UTF8Encoding(false));
            WriteArchetype(folder, asset, bounds);
            progress?.Report("In CodeWalker's RPF Explorer (edit mode), use Import XML on " + file + " and " + asset + ".ytyp.xml. " +
                "The prop has no collision.");
            return file;
        }

        private static void AddTriangle(Geometry geometry, ExportScene scene, ObjTriangle triangle, bool back, Box bounds)
        {
            WavefrontModel model = scene.Model;
            float[][] points = triangle.Corners.Select(c => ToGame(scene.Point(model.Positions[c.Position]))).ToArray();
            float[] face = Normalise(Cross(Subtract(points[1], points[0]), Subtract(points[2], points[0])));
            foreach (int i in back ? new[] { 0, 2, 1 } : new[] { 0, 1, 2 })
            {
                ObjCorner corner = triangle.Corners[i];
                float[] normal = corner.Normal >= 0 ? Normalise(ToGame(ExportScene.Direction(model.Normals[corner.Normal]))) : face;
                if (back)
                    normal = new[] { -normal[0], -normal[1], -normal[2] };
                float[] uv = corner.Texture >= 0 ? model.Texcoords[corner.Texture] : new float[2];
                // Direct3D's V runs down the texture.
                string vertex = Triple(points[i]) + "   " + Triple(normal) + "   255 255 255 255   " + F(uv[0]) + " " + F(1 - uv[1]);
                if (!geometry.Lookup.TryGetValue(vertex, out int index))
                {
                    geometry.Lookup[vertex] = index = geometry.Vertices.Count;
                    geometry.Vertices.Add(vertex);
                    geometry.Bounds.Add(points[i]);
                    bounds.Add(points[i]);
                }
                geometry.Indices.Add(index);
            }
        }

        // The scene (Y up, facing +Z) to GTA V (Z up, facing +Y): a rotation, so triangle winding is kept.
        internal static float[] ToGame(float[] p) => new[] { -p[0], p[2], p[1] };

        // Writes an uncompressed BGRA DDS with mipmaps, sides rounded to powers of two. Returns OPAQUE, MASK or BLEND.
        internal static string WriteTexture(string source, ObjMaterial material, string target, out int width, out int height, out int levels)
        {
            Picture picture;
            if (source != null)
                picture = Picture.Load(source);
            else
            {
                picture = new Picture(4, 4);
                picture.Clear(unchecked((int)0xFF000000) | Channel(material.Diffuse[0]) << 16 | Channel(material.Diffuse[1]) << 8 |
                    Channel(material.Diffuse[2]));
            }
            using (picture)
            {
                width = PowerOfTwo(picture.Width);
                height = PowerOfTwo(picture.Height);
                levels = 1;
                for (int w = width, h = height; w > 4 && h > 4; w /= 2, h /= 2)
                    levels++;
                string alpha = "OPAQUE";
                using (var writer = new BinaryWriter(File.Create(target)))
                {
                    writer.Write(0x20534444); // "DDS "
                    foreach (int value in new[] { 124, 0x2100F, height, width, width * 4, 0, levels })
                        writer.Write(value);
                    writer.Write(new byte[44]);
                    foreach (uint value in new uint[] { 32, 0x41, 0, 32, 0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000, 0x401008, 0, 0, 0, 0 })
                        writer.Write(value);
                    for (int level = 0; level < levels; level++)
                        using (Picture mip = picture.Resized(width >> level, height >> level))
                        {
                            int[] pixels = mip.GetPixels();
                            long transparent = 0, partial = 0;
                            for (int i = 0; i < pixels.Length; i++)
                            {
                                int a = (int)Math.Round(((pixels[i] >> 24) & 255) * Math.Max(0, Math.Min(1, material.Opacity)));
                                pixels[i] = (pixels[i] & 0x00FFFFFF) | a << 24;
                                if (a <= 5)
                                    transparent++;
                                else if (a < 250)
                                    partial++;
                                writer.Write(pixels[i]);
                            }
                            // The full-size image decides, as GltfWriter.AlphaMode does.
                            if (level == 0 && transparent + partial > 0)
                                alpha = material.Opacity >= 1 && partial <= 0.05 * pixels.Length ? "MASK" : "BLEND";
                        }
                }
                return alpha;
            }
        }

        private static void WriteArchetype(string folder, string asset, Box bounds)
        {
            var xml = new StringBuilder();
            xml.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<CMapTypes>\n <extensions />\n <archetypes>\n")
                .Append("  <Item type=\"CBaseArchetypeDef\">\n")
                .Append("   <lodDist value=\"").Append(F(LodDistance)).Append("\" />\n")
                .Append("   <flags value=\"32\" />\n   <specialAttribute value=\"0\" />\n");
            Vector(xml, "   ", "bbMin", bounds.Min);
            Vector(xml, "   ", "bbMax", bounds.Max);
            Vector(xml, "   ", "bsCentre", bounds.Centre);
            xml.Append("   <bsRadius value=\"").Append(F(bounds.Radius)).Append("\" />\n")
                .Append("   <hdTextureDist value=\"100\" />\n")
                .Append("   <name>").Append(asset).Append("</name>\n")
                .Append("   <textureDictionary />\n   <clipDictionary />\n   <drawableDictionary />\n   <physicsDictionary />\n")
                .Append("   <assetType>ASSET_TYPE_DRAWABLE</assetType>\n")
                .Append("   <assetName>").Append(asset).Append("</assetName>\n")
                .Append("   <extensions />\n  </Item>\n </archetypes>\n")
                .Append(" <name>").Append(asset).Append("</name>\n <dependencies />\n <compositeEntityTypes />\n</CMapTypes>\n");
            File.WriteAllText(Path.Combine(folder, asset + ".ytyp.xml"), xml.ToString(), new UTF8Encoding(false));
        }

        private static int PowerOfTwo(int size)
        {
            int result = 4;
            while (result < size && result < MaxTextureSize)
                result *= 2;
            return result;
        }

        private static int Channel(float value) => (int)Math.Round(Math.Max(0, Math.Min(1, value)) * 255);

        internal static float[] Subtract(float[] a, float[] b) => new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };

        internal static float[] Cross(float[] a, float[] b) =>
            new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };

        internal static float[] Normalise(float[] v)
        {
            float length = (float)Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
            return length > 1e-12f ? new[] { v[0] / length, v[1] / length, v[2] / length } : new float[] { 0, 0, 1 };
        }

        internal static string F(float value) => value.ToString("0.########", CultureInfo.InvariantCulture);

        internal static string Triple(float[] v) => F(v[0]) + " " + F(v[1]) + " " + F(v[2]);

        private static void Vector(StringBuilder xml, string indent, string tag, float[] v) =>
            xml.Append(indent).Append('<').Append(tag).Append(" x=\"").Append(F(v[0])).Append("\" y=\"").Append(F(v[1]))
                .Append("\" z=\"").Append(F(v[2])).Append("\" />\n");

        private static void Vector4(StringBuilder xml, string indent, string tag, float[] v) =>
            xml.Append(indent).Append('<').Append(tag).Append(" x=\"").Append(F(v[0])).Append("\" y=\"").Append(F(v[1]))
                .Append("\" z=\"").Append(F(v[2])).Append("\" w=\"0\" />\n");
    }
}
