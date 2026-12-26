using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;

namespace Rbx2Source.Export
{
    // A GTA V ped to build on, exported once from the user's game with CodeWalker (RPF Explorer > Export XML): <ped>.yft.xml
    // (skeleton and ragdoll physics) and, beside it, <ped>.ydd.xml (the ped shader and model settings). RoPorter ships none
    // of the game's files.
    public sealed class GtaVDonor
    {
        public string Yft { get; }
        public string Ydd { get; }

        private GtaVDonor(string yft, string ydd)
        {
            Yft = yft;
            Ydd = ydd;
        }

        public static GtaVDonor Open(string yft)
        {
            const string extension = ".yft.xml";
            if (string.IsNullOrWhiteSpace(yft) || !yft.EndsWith(extension, StringComparison.OrdinalIgnoreCase) || !File.Exists(yft))
                throw new InvalidDataException("Choose a donor ped: the .yft.xml of a GTA V ped (such as a_m_y_skater_01), exported with CodeWalker.");
            string ydd = yft.Substring(0, yft.Length - extension.Length) + ".ydd.xml";
            if (!File.Exists(ydd))
                throw new InvalidDataException("Export the donor ped's .ydd.xml too, into the same folder: " + ydd + " was not found.");
            return new GtaVDonor(yft, ydd);
        }
    }

    // Builds an add-on ped (a new model, replacing nothing) as CodeWalker XML: <name>/ holds setup2.xml, content.xml and
    // data/peds.meta for a DLC pack, and peds/ the ped's .ydd, .yft, .ymt and .ytd for the pack's peds.rpf.
    public static class GtaVPedExporter
    {
        private const int MaxVertices = 65535;
        // The sole lies about this far below the toe bone.
        private const double ToeHeight = 0.03;

        // From a ped's frame (Z up, facing -Y, its left at +X) to the export scene's (Y up, facing +Z).
        private static readonly double[] ToScene = { 1, 0, 0, 0, 0, 1, 0, -1, 0 };

        // The inverse of ToScene. Props face the other way and use GtaVExporter.ToGame.
        private static float[] ToPed(float[] p) => new[] { p[0], -p[2], p[1] };

        private sealed class Mesh
        {
            public readonly List<string> Vertices = new List<string>();
            public readonly List<int> Indices = new List<int>();
            public readonly Dictionary<string, int> Lookup = new Dictionary<string, int>(StringComparer.Ordinal);
        }

        private static double Number(XElement element, string attribute) =>
            double.Parse(element?.Attribute(attribute)?.Value ?? throw new InvalidDataException("The donor skeleton is incomplete."),
                CultureInfo.InvariantCulture);

        // The donor's bones in the scene's frame with the ground at height 0, and the ground's height in the game's frame
        // (a ped's origin is at its middle, not its feet).
        public static TargetSkeleton Skeleton(GtaVDonor donor, out double ground)
        {
            XElement list = XDocument.Load(donor.Yft).Descendants("Skeleton").Elements("Bones").FirstOrDefault()
                ?? throw new InvalidDataException("The donor .yft.xml has no skeleton.");
            var names = new List<string>();
            var parents = new List<int>();
            var positions = new List<double[]>();
            var rotations = new List<double[]>();
            foreach (XElement bone in list.Elements("Item"))
            {
                int parent = (int)Number(bone.Element("ParentIndex"), "value");
                if (parent >= names.Count)
                    throw new InvalidDataException("The donor skeleton lists a bone before its parent.");
                XElement t = bone.Element("Translation"), r = bone.Element("Rotation");
                double[] position = { Number(t, "x"), Number(t, "y"), Number(t, "z") };
                double x = Number(r, "x"), y = Number(r, "y"), z = Number(r, "z"), w = Number(r, "w");
                double[] rotation =
                {
                    1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w),
                    2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w),
                    2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)
                };
                if (parent >= 0)
                {
                    position = Matrix.Add(positions[parent], Matrix.Apply(rotations[parent], position));
                    rotation = Matrix.Multiply(rotations[parent], rotation);
                }
                names.Add((string)bone.Element("Name"));
                parents.Add(parent);
                positions.Add(position);
                rotations.Add(rotation);
            }
            if (names.Count > 256)
                throw new InvalidDataException("The donor skeleton has more than 256 bones.");

            double[] toes = names.Select((name, i) => name == "SKEL_L_Toe0" || name == "SKEL_R_Toe0" ? positions[i][2] : double.NaN)
                .Where(height => !double.IsNaN(height)).ToArray();
            if (toes.Length == 0)
                throw new InvalidDataException("The donor is not a human ped: it has no SKEL_L_Toe0 / SKEL_R_Toe0 bones.");
            double floor = toes.Min() - ToeHeight;
            ground = floor;

            TargetSkeleton skeleton = TargetSkeleton.FromWorld(Enumerable.Range(0, names.Count).Select(i =>
                (names[i], parents[i], new[] { positions[i][0], positions[i][1], positions[i][2] - floor }, rotations[i])), ToScene, 1);
            foreach (string required in new[] { "SKEL_Pelvis", "SKEL_Head", "SKEL_L_UpperArm", "SKEL_R_UpperArm", "SKEL_L_Thigh", "SKEL_R_Thigh" })
                if (skeleton.Find(required) == null)
                    throw new InvalidDataException("The donor is not a human ped: it has no " + required + " bone.");

            string[] rigFingers = { "Thumb", "Index", "Middle", "Ring", "Little" };
            string[] phalanges = { "Proximal", "Intermediate", "Distal" };
            skeleton.MapHumanoid(part =>
            {
                switch (part)
                {
                    case "Hips": return "SKEL_Pelvis";
                    case "Spine": return "SKEL_Spine1";
                    case "Chest": return "SKEL_Spine2";
                    case "UpperChest": return "SKEL_Spine3";
                    case "Neck": return "SKEL_Neck_1";
                    case "Head": return "SKEL_Head";
                }
                return null;
            }, (side, part) =>
            {
                string bone = "SKEL_" + side.Substring(0, 1) + "_";
                switch (part)
                {
                    case "Shoulder": return bone + "Clavicle";
                    case "UpperArm": return bone + "UpperArm";
                    case "LowerArm": return bone + "Forearm";
                    case "Hand": return bone + "Hand";
                    case "UpperLeg": return bone + "Thigh";
                    case "LowerLeg": return bone + "Calf";
                    case "Foot": return bone + "Foot";
                    case "Toes": return bone + "Toe0";
                }
                // Finger<finger><joint>: thumb 0 to little 4.
                for (int f = 0; f < rigFingers.Length; f++)
                    for (int p = 0; p < phalanges.Length; p++)
                        if (part == rigFingers[f] + phalanges[p])
                            return bone + "Finger" + f + p;
                return null;
            });
            return skeleton;
        }

        // The model must already have one material (a single texture). Returns the .ydd.xml's path relative to folder.
        public static string Export(ExportScene scene, Dictionary<string, string> textures, string folder, string name, GtaVDonor donor,
            IProgress<string> progress, CancellationToken cancellation)
        {
            WavefrontModel model = scene.Model;
            string[] materials = model.Triangles.Select(t => t.Material).Distinct().ToArray();
            if (materials.Length != 1)
                throw new InvalidDataException("A GTA V ped needs the avatar merged into one texture.");
            if (scene.Rig == null)
                throw new InvalidDataException("Only avatars and bundles can become peds.");

            TargetSkeleton skeleton = Skeleton(donor, out double ground);
            SourceExporter.BakeDefaultExpression(model, scene.Face);
            skeleton.Pose(model, scene.Rig);
            var fullSize = new ExportScene(model, scene.Rig, null, 1);
            var sized = new ExportScene(model, scene.Rig, null, (float)skeleton.FitScale(fullSize));
            // The animations place the bones, so the avatar is moved onto the donor's joints.
            ExportScene fitted = skeleton.FitMesh(sized, connect: true);

            string asset = GtaVExporter.AssetName(name);
            string root = Path.Combine(folder, asset);
            string peds = Path.Combine(root, "peds");
            string textureFolder = Path.Combine(peds, asset);
            Directory.CreateDirectory(textureFolder);
            Directory.CreateDirectory(Path.Combine(root, "data"));
            progress?.Report("Writing GTA V add-on ped " + asset + " (" + model.Triangles.Count + " triangles, " + skeleton.Bones.Count + " bones)...");
            cancellation.ThrowIfCancellationRequested();

            const string diffuse = "head_diff_000_a_whi", bump = "rbx_flat_n", specular = "rbx_black_s";
            ObjMaterial material = model.Materials[materials[0]];
            string source = textures.TryGetValue(materials[0], out string relative)
                ? Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar)) : null;
            WriteText(Path.Combine(peds, asset + ".ytd.xml"), "<TextureDictionary>\n" +
                Texture(textureFolder, diffuse, "DIFFUSE", source, material) + "</TextureDictionary>\n");
            string embedded = Texture(textureFolder, bump, "NORMAL", null, Solid(0.5f, 0.5f, 1)) +
                Texture(textureFolder, specular, "SPECULAR", null, Solid(0, 0, 0));

            WriteDrawable(Path.Combine(peds, asset + ".ydd.xml"), donor, skeleton, fitted, ground, embedded,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["DiffuseSampler"] = diffuse,
                    ["BumpSampler"] = bump,
                    ["SpecSampler"] = specular
                });
            WriteText(Path.Combine(peds, asset + ".ymt.xml"), Variation);
            WriteText(Path.Combine(root, "data", "peds.meta"), PedsMeta.Replace("{name}", asset));
            WriteText(Path.Combine(root, "content.xml"), Content.Replace("{name}", asset));
            WriteText(Path.Combine(root, "setup2.xml"), Setup.Replace("{name}", asset));
            WriteText(Path.Combine(root, "INSTALL.txt"), Install.Replace("{name}", asset));
            progress?.Report("Add-on ped " + asset + " written; " + Path.Combine(asset, "INSTALL.txt") + " says how to pack it.");
            return asset + "/peds/" + asset + ".ydd.xml";
        }

        private static ObjMaterial Solid(float r, float g, float b) => new ObjMaterial { Diffuse = new[] { r, g, b } };

        private static string Texture(string folder, string name, string usage, string source, ObjMaterial material)
        {
            GtaVExporter.WriteTexture(source, material, Path.Combine(folder, name + ".dds"), out int width, out int height, out int levels);
            return " <Item>\n  <Name>" + name + "</Name>\n  <Unk32 value=\"128\" />\n  <Usage>" + usage + "</Usage>\n" +
                "  <UsageFlags>0</UsageFlags>\n  <ExtraFlags value=\"0\" />\n  <Width value=\"" + width + "\" />\n" +
                "  <Height value=\"" + height + "\" />\n  <MipLevels value=\"" + levels + "\" />\n  <Format>D3DFMT_A8R8G8B8</Format>\n" +
                "  <FileName>" + name + ".dds</FileName>\n </Item>\n";
        }

        // The donor's first drawable with the avatar's mesh and textures: its ped shader (with every parameter the game
        // expects) and model settings are kept.
        private static void WriteDrawable(string path, GtaVDonor donor, TargetSkeleton skeleton, ExportScene scene, double ground,
            string embedded, Dictionary<string, string> samplers)
        {
            XDocument document = XDocument.Load(donor.Ydd);
            var shaders = document.Descendants("ShaderGroup").Elements("Shaders").Elements("Item").ToList();
            // A ped shader together with a donor geometry that uses it: the geometry's vertex layout is one the shader accepts.
            var candidates = (from s in shaders
                              where ((string)s.Element("Name") ?? "").StartsWith("ped", StringComparison.OrdinalIgnoreCase)
                              let owner = s.Ancestors("ShaderGroup").First().Parent
                              let index = s.ElementsBeforeSelf("Item").Count()
                              from m in owner.Elements("DrawableModelsHigh").Elements("Item")
                              from g in m.Elements("Geometries").Elements("Item")
                              where (int?)g.Element("ShaderIndex")?.Attribute("value") == index
                              let layout = g.Element("VertexBuffer")?.Element("Layout")
                              where layout != null && layout.Element("BlendIndices") != null
                              select new { Shader = s, Drawable = owner, Model = m, Layout = layout }).ToList();
            var chosen = candidates.FirstOrDefault(c => (string)c.Shader.Element("Name") == "ped_default") ?? candidates.FirstOrDefault()
                ?? throw new InvalidDataException("The donor .ydd.xml has no skinned geometry with a ped shader.");
            XElement shader = chosen.Shader;
            XElement drawable = new XElement(chosen.Drawable);
            XElement donorModel = chosen.Model;
            XElement vertexLayout = new XElement(chosen.Layout);
            string[] semantics = vertexLayout.Elements().Select(e => e.Name.LocalName).ToArray();

            shader = new XElement(shader);
            foreach (XElement parameter in shader.Elements("Parameters").Elements("Item").Where(p => (string)p.Attribute("type") == "Texture"))
                if (samplers.TryGetValue((string)parameter.Attribute("name") ?? "", out string texture))
                    parameter.ReplaceNodes(new XElement("Name", texture));

            Mesh[] meshes = Meshes(skeleton, scene, ground, semantics);
            var min = new[] { float.MaxValue, float.MaxValue, float.MaxValue };
            var max = new[] { float.MinValue, float.MinValue, float.MinValue };
            foreach (float[] position in scene.Model.Triangles.SelectMany(t => t.Corners).Select(c => Game(scene, c.Position, ground)))
                for (int a = 0; a < 3; a++)
                {
                    min[a] = Math.Min(min[a], position[a]);
                    max[a] = Math.Max(max[a], position[a]);
                }
            float[] centre = { (min[0] + max[0]) / 2, (min[1] + max[1]) / 2, (min[2] + max[2]) / 2 };
            float radius = (float)Math.Sqrt(Enumerable.Range(0, 3).Sum(a => Math.Pow((max[a] - min[a]) / 2, 2)));

            XElement Vector(string tag, float[] v, bool four = false)
            {
                var element = new XElement(tag, new XAttribute("x", GtaVExporter.F(v[0])), new XAttribute("y", GtaVExporter.F(v[1])),
                    new XAttribute("z", GtaVExporter.F(v[2])));
                if (four)
                    element.Add(new XAttribute("w", "0"));
                return element;
            }
            drawable.SetElementValue("Name", "head_000_r");
            drawable.Element("BoundingSphereCenter")?.ReplaceWith(Vector("BoundingSphereCenter", centre));
            drawable.Element("BoundingSphereRadius")?.SetAttributeValue("value", GtaVExporter.F(radius));
            drawable.Element("BoundingBoxMin")?.ReplaceWith(Vector("BoundingBoxMin", min));
            drawable.Element("BoundingBoxMax")?.ReplaceWith(Vector("BoundingBoxMax", max));
            drawable.Elements().Where(e => e.Name == "Skeleton" || e.Name == "Joints" || e.Name == "Bounds" || e.Name == "Lights" ||
                e.Name.LocalName.StartsWith("DrawableModels", StringComparison.Ordinal)).Remove();
            drawable.Element("ShaderGroup").ReplaceWith(new XElement("ShaderGroup",
                XElement.Parse("<TextureDictionary>" + embedded + "</TextureDictionary>"), new XElement("Shaders", shader)));

            // The donor .yft's skeleton goes into the drawable too: the bone indices above refer to it, and tools that
            // open the .ydd on its own would otherwise show a mesh without bones.
            XElement bones = XDocument.Load(donor.Yft).Descendants("Skeleton").First(s => s.Element("Bones") != null);
            drawable.Add(new XElement(bones));
            XElement joints = bones.Parent.Element("Joints");
            if (joints != null)
                drawable.Add(new XElement(joints));

            string boneIds = string.Join(", ", Enumerable.Range(0, skeleton.Bones.Count));
            var geometries = new XElement("Geometries", meshes.Select(mesh => new XElement("Item",
                new XElement("ShaderIndex", new XAttribute("value", 0)),
                Vector("BoundingBoxMin", min, true), Vector("BoundingBoxMax", max, true),
                new XElement("BoneIDs", boneIds),
                new XElement("VertexBuffer",
                    new XElement("Flags", new XAttribute("value", 0)),
                    new XElement(vertexLayout),
                    new XElement("Data", "\n" + string.Join("\n", mesh.Vertices) + "\n")),
                new XElement("IndexBuffer", new XElement("Data", "\n" + string.Join("\n",
                    Enumerable.Range(0, (mesh.Indices.Count + 23) / 24).Select(row => string.Join(" ", mesh.Indices.Skip(row * 24).Take(24)))) + "\n")))));
            var newModel = new XElement("Item", donorModel.Elements().Where(e => e.Name != "Geometries"), geometries);
            newModel.SetElementValue("HasSkin", null);
            newModel.Add(new XElement("HasSkin", new XAttribute("value", 1)));
            drawable.Add(new XElement("DrawableModelsHigh", newModel));

            new XDocument(new XDeclaration("1.0", "UTF-8", null), new XElement("DrawableDictionary", drawable)).Save(path);
        }

        private static float[] Game(ExportScene scene, int position, double ground)
        {
            float[] p = ToPed(scene.Point(scene.Model.Positions[position]));
            p[2] += (float)ground;
            return p;
        }

        private static Mesh[] Meshes(TargetSkeleton skeleton, ExportScene scene, double ground, string[] semantics)
        {
            WavefrontModel model = scene.Model;
            AvatarRig rig = scene.Rig;
            int[] boneOf = skeleton.RigToBone();
            var meshes = new List<Mesh> { new Mesh() };
            foreach (ObjTriangle triangle in model.Triangles)
            {
                Mesh mesh = meshes[meshes.Count - 1];
                // Indices are 16-bit.
                if (mesh.Vertices.Count > MaxVertices - 6)
                    meshes.Add(mesh = new Mesh());
                float[][] points = triangle.Corners.Select(c => Game(scene, c.Position, ground)).ToArray();
                float[][] uvs = triangle.Corners.Select(c =>
                {
                    float[] uv = c.Texture >= 0 ? model.Texcoords[c.Texture] : new float[2];
                    return new[] { uv[0], 1 - uv[1] };
                }).ToArray();
                float[] e1 = GtaVExporter.Subtract(points[1], points[0]), e2 = GtaVExporter.Subtract(points[2], points[0]);
                float[] face = GtaVExporter.Normalise(GtaVExporter.Cross(e1, e2));
                float du1 = uvs[1][0] - uvs[0][0], dv1 = uvs[1][1] - uvs[0][1], du2 = uvs[2][0] - uvs[0][0], dv2 = uvs[2][1] - uvs[0][1];
                float determinant = du1 * dv2 - du2 * dv1;
                float[] tangent = Math.Abs(determinant) < 1e-12f ? GtaVExporter.Normalise(e1)
                    : GtaVExporter.Normalise(Enumerable.Range(0, 3).Select(a => (e1[a] * dv2 - e2[a] * dv1) / determinant).ToArray());

                // Twice, the second time facing the other way, for a double-sided material.
                for (int side = 0; side < (model.Materials[triangle.Material].DoubleSided ? 2 : 1); side++)
                    foreach (int i in side == 0 ? new[] { 0, 1, 2 } : new[] { 0, 2, 1 })
                    {
                        ObjCorner corner = triangle.Corners[i];
                        float[] normal = corner.Normal >= 0
                            ? GtaVExporter.Normalise(ToPed(ExportScene.Direction(model.Normals[corner.Normal]))) : face;
                        if (side == 1)
                            normal = new[] { -normal[0], -normal[1], -normal[2] };
                        string skin = Skin(rig, boneOf, corner.Position);
                        int split = skin.IndexOf("   ", StringComparison.Ordinal);
                        string uv = GtaVExporter.F(uvs[i][0]) + " " + GtaVExporter.F(uvs[i][1]);
                        // The columns follow the donor's layout.
                        string vertex = string.Join("   ", semantics.Select(semantic =>
                        {
                            switch (semantic)
                            {
                                case "Position": return GtaVExporter.Triple(points[i]);
                                case "BlendWeights": return skin.Substring(0, split);
                                case "BlendIndices": return skin.Substring(split + 3);
                                case "Normal": return GtaVExporter.Triple(normal);
                                case "Colour0": return "255 255 255 255";
                                // Zero, so the shader adds no secondary motion.
                                case "Colour1": return "0 0 0 0";
                                case "TexCoord0":
                                case "TexCoord1": return uv;
                                case "Tangent": return GtaVExporter.Triple(tangent) + " " + (determinant < 0 ? "-1" : "1");
                                default: throw new InvalidDataException("Unsupported vertex element in the donor: " + semantic);
                            }
                        }));
                        if (!mesh.Lookup.TryGetValue(vertex, out int index))
                        {
                            mesh.Lookup[vertex] = index = mesh.Vertices.Count;
                            mesh.Vertices.Add(vertex);
                        }
                        mesh.Indices.Add(index);
                    }
            }
            return meshes.ToArray();
        }

        // Four weights (bytes summing to 255), then their four bone indices.
        private static string Skin(AvatarRig rig, int[] boneOf, int position)
        {
            var byBone = new Dictionary<int, double>();
            for (int k = 0; k < 4; k++)
                if (rig.Weights[position][k] > 0)
                {
                    int bone = boneOf[rig.Joints[position][k]];
                    byBone[bone] = (byBone.TryGetValue(bone, out double sum) ? sum : 0) + rig.Weights[position][k];
                }
            if (byBone.Count == 0)
                byBone[boneOf[AvatarRig.Hips]] = 1;
            var top = byBone.OrderByDescending(pair => pair.Value).ToList();
            double total = top.Sum(pair => pair.Value);
            var weights = new int[4];
            var bones = new int[4];
            for (int i = 0; i < top.Count; i++)
            {
                weights[i] = (int)Math.Round(top[i].Value / total * 255);
                bones[i] = top[i].Key;
            }
            weights[0] += 255 - weights.Sum();
            return string.Join(" ", weights) + "   " + string.Join(" ", bones);
        }

        private static void WriteText(string path, string text) => File.WriteAllText(path,
            (path.EndsWith(".txt", StringComparison.Ordinal) ? "" : "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n") + text, new UTF8Encoding(false));

        // One component (head, index 0) with one drawable and one texture holds the whole avatar.
        private const string Variation = @"<CPedVariationInfo>
 <bHasTexVariations value=""false"" />
 <bHasDrawblVariations value=""false"" />
 <bHasLowLODs value=""false"" />
 <bIsSuperLOD value=""false"" />
 <availComp>0 255 255 255 255 255 255 255 255 255 255 255</availComp>
 <aComponentData3 itemType=""CPVComponentData"">
  <Item>
   <numAvailTex value=""1"" />
   <aDrawblData3 itemType=""CPVDrawblData"">
    <Item>
     <propMask value=""17"" />
     <numAlternatives value=""0"" />
     <aTexData itemType=""CPVTextureData"">
      <Item>
       <texId value=""1"" />
       <distribution value=""255"" />
      </Item>
     </aTexData>
     <clothData>
      <ownsCloth value=""false"" />
     </clothData>
    </Item>
   </aDrawblData3>
  </Item>
 </aComponentData3>
 <aSelectionSets itemType=""CPedSelectionSet"" />
 <compInfos itemType=""CComponentInfo"">
  <Item>
   <pedXml_audioID />
   <pedXml_audioID2 />
   <pedXml_expressionMods>0 0 0 0 0</pedXml_expressionMods>
   <flags value=""0"" />
   <inclusions>0</inclusions>
   <exclusions>0</exclusions>
   <pedXml_vfxComps>PV_COMP_HEAD</pedXml_vfxComps>
   <pedXml_flags value=""0"" />
   <pedXml_compIdx value=""0"" />
   <pedXml_drawblIdx value=""0"" />
  </Item>
 </compInfos>
 <propInfo>
  <numAvailProps value=""0"" />
  <aPropMetaData itemType=""CPedPropMetaData"" />
  <aAnchors itemType=""CAnchorProps"" />
 </propInfo>
 <dlcName />
</CPedVariationInfo>
";

        private const string PedsMeta = @"<CPedModelInfo__InitDataList>
  <residentTxd>comp_peds_generic</residentTxd>
  <residentAnims />
  <InitDatas>
    <Item>
      <Name>{name}</Name>
      <PropsName>null</PropsName>
      <ClipDictionaryName>move_m@generic</ClipDictionaryName>
      <BlendShapeFileName>null</BlendShapeFileName>
      <ExpressionSetName>expr_set_ambient_male</ExpressionSetName>
      <ExpressionDictionaryName>default</ExpressionDictionaryName>
      <ExpressionName>default</ExpressionName>
      <Pedtype>CIVMALE</Pedtype>
      <MovementClipSet>move_m@generic</MovementClipSet>
      <StrafeClipSet>move_ped_strafing</StrafeClipSet>
      <MovementToStrafeClipSet>move_ped_to_strafe</MovementToStrafeClipSet>
      <InjuredStrafeClipSet>move_strafe_injured</InjuredStrafeClipSet>
      <FullBodyDamageClipSet>dam_ko</FullBodyDamageClipSet>
      <AdditiveDamageClipSet>dam_ad</AdditiveDamageClipSet>
      <DefaultGestureClipSet>ANIM_GROUP_GESTURE_M_GENERIC</DefaultGestureClipSet>
      <FacialClipsetGroupName>facial_clipset_group_gen_male</FacialClipsetGroupName>
      <DefaultVisemeClipSet>ANIM_GROUP_VISEMES_M_LO</DefaultVisemeClipSet>
      <PoseMatcherName>Male</PoseMatcherName>
      <PoseMatcherProneName>Male_prone</PoseMatcherProneName>
      <GetupSetHash>NMBS_SLOW_GETUPS</GetupSetHash>
      <CreatureMetadataName>null</CreatureMetadataName>
      <DecisionMakerName>DEFAULT</DecisionMakerName>
      <MotionTaskDataSetName>STANDARD_PED</MotionTaskDataSetName>
      <DefaultTaskDataSetName>STANDARD_PED</DefaultTaskDataSetName>
      <PedCapsuleName>STANDARD_MALE</PedCapsuleName>
      <RelationshipGroup>CIVMALE</RelationshipGroup>
      <NavCapabilitiesName>STANDARD_PED</NavCapabilitiesName>
      <PerceptionInfo>DEFAULT_PERCEPTION</PerceptionInfo>
      <DefaultBrawlingStyle>BS_AI</DefaultBrawlingStyle>
      <DefaultUnarmedWeapon>WEAPON_UNARMED</DefaultUnarmedWeapon>
      <Personality>SERVICEMALES</Personality>
      <CombatInfo>DEFAULT</CombatInfo>
      <VfxInfoName>VFXPEDINFO_HUMAN_GENERIC</VfxInfoName>
      <AmbientClipsForFlee>FLEE</AmbientClipsForFlee>
      <AbilityType>SAT_NONE</AbilityType>
      <ThermalBehaviour>TB_WARM</ThermalBehaviour>
      <SuperlodType>SLOD_HUMAN</SuperlodType>
      <ScenarioPopStreamingSlot>SCENARIO_POP_STREAMING_NORMAL</ScenarioPopStreamingSlot>
      <DefaultSpawningPreference>DSP_NORMAL</DefaultSpawningPreference>
      <IsStreamedGfx value=""false"" />
    </Item>
  </InitDatas>
</CPedModelInfo__InitDataList>
";

        private const string Content = @"<CDataFileMgr__ContentsOfDataFileXml>
  <disabledFiles />
  <includedXmlFiles />
  <includedDataFiles />
  <dataFiles>
    <Item>
      <filename>dlc_{name}:/data/peds.meta</filename>
      <fileType>PED_METADATA_FILE</fileType>
      <overlay value=""false"" />
      <disabled value=""true"" />
      <persistent value=""false"" />
    </Item>
    <Item>
      <filename>dlc_{name}:/%PLATFORM%/models/cdimages/peds.rpf</filename>
      <fileType>RPF_FILE</fileType>
      <overlay value=""false"" />
      <disabled value=""true"" />
      <persistent value=""true"" />
    </Item>
  </dataFiles>
  <contentChangeSets>
    <Item>
      <changeSetName>{name}_AUTOGEN</changeSetName>
      <filesToDisable />
      <filesToEnable>
        <Item>dlc_{name}:/data/peds.meta</Item>
        <Item>dlc_{name}:/%PLATFORM%/models/cdimages/peds.rpf</Item>
      </filesToEnable>
    </Item>
  </contentChangeSets>
  <patchFiles />
</CDataFileMgr__ContentsOfDataFileXml>
";

        private const string Setup = @"<SSetupData>
  <deviceName>dlc_{name}</deviceName>
  <datFile>content.xml</datFile>
  <timeStamp>25/12/2026 00:00:00</timeStamp>
  <nameHash>{name}</nameHash>
  <contentChangeSetGroups>
    <Item>
      <NameHash>GROUP_STARTUP</NameHash>
      <ContentChangeSets>
        <Item>{name}_AUTOGEN</Item>
      </ContentChangeSets>
    </Item>
  </contentChangeSetGroups>
  <type>EXTRACONTENT_COMPAT_PACK</type>
  <order value=""30"" />
</SSetupData>
";

        private const string Install = @"Add-on ped {name} (GTA V Legacy). Replaces nothing. Use CodeWalker's RPF Explorer in edit mode, on your mods folder.

1. Create mods/update/x64/dlcpacks/{name}/dlc.rpf.
2. In dlc.rpf put setup2.xml and content.xml at the top, and data/peds.meta in a data folder (plain file copies).
3. Create x64/models/cdimages/peds.rpf inside dlc.rpf.
4. In peds.rpf use Import XML on {name}.ydd.xml, {name}.ymt.xml and {name}.ytd.xml
   (keep the {name} texture folder beside them on disk). Then add the donor's original binary .yft, not its XML,
   and rename it to {name}.yft.
5. In mods/update/update.rpf, add to common/data/dlclist.xml:  <Item>dlcpacks:/{name}/</Item>
6. In game, change model with a trainer and enter: {name}

INSTRUCTIONS FOR Ped Selector mod:
1. Open mods\update\x64\dlcpacks\pedselector\dlc.rpf\peds.rpf
2. In the rpf, import XML on {name}.ydd.xml, .ymt.xml, etc..
3. Add the donor's original binary .yft or import its XML, then rename to {name}.yft
4. Add model with PedSelector.exe using Add Peds
5. In game, change model with Ped Selector
";
    }
}