using System;
using System.Linq;

namespace Rbx2Source.Export
{
    // A part's surface types (studs, inlets, universal): Roblox draws them from one atlas (studs.png, from the client's
    // studs.dds) that it multiplies onto the part's colour and material, neutral at grey 128. The atlas is 2 studs wide and
    // holds four sections 8 studs tall each: studs, glue, inlets and universal. Exported, a surface becomes a texture 8 studs
    // square: the section repeated across, times the part's material texture (which repeats every 4 studs).
    internal static class PartSurfaces
    {
        // NormalId order: Right, Top, Back, Left, Bottom, Front.
        private static readonly string[] Properties = { "RightSurface", "TopSurface", "BackSurface", "LeftSurface", "BottomSurface", "FrontSurface" };
        // Studs across the baked texture, and its pixels per stud (the atlas's own).
        public const float Span = 8;
        private const int PerStud = 64, Size = (int)Span * PerStud;
        private const int SectionStuds = 8;
        private const int ForceFieldMaterial = 1584;

        // The atlas section per face of a part that shows a surface type, or null when it shows none. Roblox draws them on
        // blocks and wedges (not on meshes, unions, balls or cylinders, nor on Neon or ForceField), and today only these
        // three: Smooth, Weld, Glue and the joint types (hinge, motor) show as a plain face.
        public static int[] Read(RobloxInstance instance, PartShape shape, int material)
        {
            if (shape != PartShape.Box && shape != PartShape.Wedge && shape != PartShape.CornerWedge ||
                material == PlacedPart.NeonMaterial || material == ForceFieldMaterial)
                return null;
            int[] sections = Properties.Select(property => Section(instance.Enum(property))).ToArray();
            return sections.Any(section => section >= 0) ? sections : null;
        }

        // SurfaceType: Smooth 0, Glue 1, Weld 2, Studs 3, Inlet 4, Universal 5...
        private static int Section(int? type) => type == 3 ? 0 : type == 4 ? 2 : type == 5 ? 3 : -1;

        public static string Name(int section) => section == 0 ? "Studs" : section == 2 ? "Inlet" : section == 3 ? "Universal" : "Glue";

        // The face (NormalId) a flat polygon of a unit block or wedge faces, or -1 for a slope.
        public static int Face(float[] normal)
        {
            float length = (float)Math.Sqrt(normal.Sum(x => x * x));
            for (int face = 0; face < 6; face++)
            {
                float[] direction = ModelFileBuilder.FaceAxes[face][0];
                if ((direction[0] * normal[0] + direction[1] * normal[1] + direction[2] * normal[2]) > 0.999f * length)
                    return face;
            }
            return -1;
        }

        // A point's place on a face, in studs from its top left corner as seen from outside (as a Decal lies), for a point in
        // the part's space.
        public static float[] Studs(PlacedPart part, int face, float[] point)
        {
            float[][] axes = ModelFileBuilder.FaceAxes[face];
            float[] right = axes[1], down = axes[2];
            float Extent(float[] axis) => Math.Abs(axis[0]) * part.Size[0] + Math.Abs(axis[1]) * part.Size[1] + Math.Abs(axis[2]) * part.Size[2];
            float Dot(float[] axis) => axis[0] * point[0] + axis[1] * point[1] + axis[2] * point[2];
            return new[] { Dot(right) + Extent(right) / 2, Dot(down) + Extent(down) / 2 };
        }

        // Model texture coordinates (from the bottom left) for a point on a face.
        public static float[] Uv(PlacedPart part, int face, float[] point)
        {
            float[] studs = Studs(part, face, point);
            return new[] { studs[0] / Span, 1 - studs[1] / Span };
        }

        // The baked texture: the section times the material's colour map (white for none) times a colour, times gain (0.5 for
        // a Source detail texture, which Source doubles as it multiplies it in).
        public static Picture Texture(int section, byte[] materialImage, float[] color, float gain)
        {
            var result = new Picture(Size, Size);
            using (Picture atlas = Picture.Load(RobloxContent.SurfaceAtlas()))
            {
                // The section's slice of the atlas, side by side across the texture.
                int sectionHeight = atlas.Height / 4, sectionWidth = atlas.Width;
                int across = (int)Math.Round(Span * (sectionHeight / (float)SectionStuds) / sectionWidth);
                for (int i = 0; i < across; i++)
                    result.Draw(atlas, i * Size / across, 0, Size / across, Size, 0, section * sectionHeight, sectionWidth, sectionHeight, replace: true);
            }
            int[] pixels = result.GetPixels();
            int[] material = null;
            if (materialImage != null)
                using (Picture source = Picture.Load(materialImage))
                using (var tiled = new Picture(Size, Size))
                {
                    // Every 4 studs.
                    int tile = (int)(Size * RobloxContent.PartStudsPerTile / Span);
                    for (int y = 0; y < Size; y += tile)
                        for (int x = 0; x < Size; x += tile)
                            tiled.Draw(source, x, y, tile, tile, replace: true);
                    material = tiled.GetPixels();
                }
            for (int i = 0; i < pixels.Length; i++)
            {
                int p = pixels[i], m = material?[i] ?? -1;
                int Channel(int shift, float tint)
                {
                    double value = ((p >> shift) & 255) / 128.0 * (((m >> shift) & 255) / 255.0) * tint * gain;
                    return (int)Math.Round(Math.Max(0, Math.Min(1, value)) * 255);
                }
                pixels[i] = unchecked((int)0xFF000000) | (Channel(16, color[0]) << 16) | (Channel(8, color[1]) << 8) | Channel(0, color[2]);
            }
            result.SetPixels(pixels);
            return result;
        }
    }
}
