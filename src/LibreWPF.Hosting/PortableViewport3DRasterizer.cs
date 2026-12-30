using System.Numerics;
using System.Runtime.CompilerServices;
using ProGPU.Wpf.Interop;

namespace LibreWPF.Hosting;

/// <summary>
/// Zero-dependency, SIMD-accelerated software 3D rasterizer for WPF <c>Viewport3D</c>
/// (<see cref="PortableViewport3DScene"/>). Supports Perspective, Orthographic, and Matrix cameras
/// (with <c>Camera.Transform</c>), Ambient/Directional/Point/Spot lights, ordered
/// Diffuse/Specular/Emissive material passes, solid/gradient/image (with Viewbox/Viewport)/visual
/// textures, near-plane clipping, Z-buffer depth testing, backface culling, and alpha blending.
/// </summary>
internal sealed class PortableViewport3DRasterizer
{
    private byte[] _rgbaBuffer = Array.Empty<byte>();
    private float[] _depthBuffer = Array.Empty<float>();
    private int _width;
    private int _height;

    private readonly Dictionary<object, CachedTexture> _textureCache = new(ReferenceEqualityComparer.Instance);
    private ulong _frameCounter;

    private sealed class CachedTexture
    {
        public byte[] Rgba = Array.Empty<byte>();
        public int Width;
        public int Height;
        public ulong LastFrame;
    }

    private struct ClipVertex
    {
        public Vector4 Clip;
        public Vector3 WorldPos;
        public Vector3 WorldNormal;
        public float U;
        public float V;
    }

    private struct LightEval
    {
        public PortableViewport3DLightKind Kind;
        public Vector3 Color;
        public Vector3 DirectionToLight; // unit vector pointing from surface toward light (Directional/Spot)
        public Vector3 SpotAxis;         // unit vector pointing from spot light outward
        public Vector3 Position;
        public float RangeSq;
        public float AttConst;
        public float AttLin;
        public float AttQuad;
        public float CosInner;
        public float CosOuter;
    }

    private readonly struct ResolvedLayer
    {
        public readonly PortableViewport3DMaterialKind Kind;
        public readonly Vector4 Color;
        public readonly Vector3 AmbientColor;
        public readonly float SpecularPower;
        public readonly PortableBrush? Brush;
        public readonly PortableTileBrush? TileBrush;
        public readonly CachedTexture? Texture;

        public ResolvedLayer(
            PortableViewport3DMaterialKind kind,
            Vector4 color,
            Vector3 ambientColor,
            float specularPower,
            PortableBrush? brush,
            PortableTileBrush? tileBrush,
            CachedTexture? texture)
        {
            Kind = kind;
            Color = color;
            AmbientColor = ambientColor;
            SpecularPower = specularPower;
            Brush = brush;
            TileBrush = tileBrush;
            Texture = texture;
        }
    }

    public ReadOnlySpan<byte> Render(
        PortableViewport3DScene scene,
        int pixelWidth,
        int pixelHeight,
        ILibreWpfResourceResolver? resourceResolver)
    {
        pixelWidth = Math.Clamp(pixelWidth, 1, 2048);
        pixelHeight = Math.Clamp(pixelHeight, 1, 2048);
        EnsureBuffers(pixelWidth, pixelHeight);
        _frameCounter++;

        int pixelCount = pixelWidth * pixelHeight;
        Array.Clear(_rgbaBuffer, 0, pixelCount * 4);
        Array.Fill(_depthBuffer, float.PositiveInfinity, 0, pixelCount);

        if (scene.Camera is null || scene.Meshes is not { Length: > 0 })
        {
            return _rgbaBuffer.AsSpan(0, pixelCount * 4);
        }

        if (!TryBuildCameraMatrices(scene.Camera, (float)pixelWidth / pixelHeight, out Matrix4x4 viewProj, out Vector3 cameraWorldPos))
        {
            return _rgbaBuffer.AsSpan(0, pixelCount * 4);
        }

        LightEval[] lights = BuildLights(scene, out Vector3 ambientSum);

        // First pass: opaque meshes (depth write enabled). Second pass: translucent meshes (depth test, alpha blend).
        for (int pass = 0; pass < 2; pass++)
        {
            bool translucentPass = pass == 1;
            for (int m = 0; m < scene.Meshes.Length; m++)
            {
                PortableViewport3DMesh mesh = scene.Meshes[m];
                if (mesh.Positions.Length < 3 || mesh.Indices.Length < 3)
                {
                    continue;
                }

                ResolvedLayer[] layers = ResolveMaterialLayers(mesh, resourceResolver, out bool isTranslucent);
                if (layers.Length == 0 || isTranslucent != translucentPass)
                {
                    continue;
                }

                RasterizeMesh(
                    mesh,
                    layers,
                    viewProj,
                    cameraWorldPos,
                    lights,
                    ambientSum,
                    isTranslucent);
            }
        }

        if (_textureCache.Count > 128)
        {
            PruneOldTextures();
        }

        return _rgbaBuffer.AsSpan(0, pixelCount * 4);
    }

    private void EnsureBuffers(int width, int height)
    {
        if (_width == width && _height == height && _rgbaBuffer.Length >= width * height * 4)
        {
            return;
        }

        _width = width;
        _height = height;
        int count = width * height;
        if (_rgbaBuffer.Length < count * 4)
        {
            _rgbaBuffer = new byte[count * 4];
        }
        if (_depthBuffer.Length < count)
        {
            _depthBuffer = new float[count];
        }
    }

    private void PruneOldTextures()
    {
        ulong cutoff = _frameCounter > 8 ? _frameCounter - 8 : 0;
        List<object>? stale = null;
        foreach (KeyValuePair<object, CachedTexture> kvp in _textureCache)
        {
            if (kvp.Value.LastFrame < cutoff)
            {
                stale ??= new List<object>();
                stale.Add(kvp.Key);
            }
        }
        if (stale is not null)
        {
            for (int i = 0; i < stale.Count; i++)
            {
                _textureCache.Remove(stale[i]);
            }
        }
    }

    private static Matrix4x4 ToMatrix4x4(in PortableMatrix4x4 m)
        => new(
            (float)m.M11, (float)m.M12, (float)m.M13, (float)m.M14,
            (float)m.M21, (float)m.M22, (float)m.M23, (float)m.M24,
            (float)m.M31, (float)m.M32, (float)m.M33, (float)m.M34,
            (float)m.M41, (float)m.M42, (float)m.M43, (float)m.M44);

    private static bool TryBuildCameraMatrices(
        PortableViewport3DCamera cam,
        float aspectRatio,
        out Matrix4x4 viewProj,
        out Vector3 cameraWorldPos)
    {
        aspectRatio = float.IsFinite(aspectRatio) && aspectRatio > 1e-4f ? aspectRatio : 1f;
        Matrix4x4 view;
        Matrix4x4 proj;

        if (cam.Kind == PortableViewport3DCameraKind.Matrix)
        {
            view = ToMatrix4x4(cam.ViewMatrix);
            proj = ToMatrix4x4(cam.ProjectionMatrix);
            viewProj = view * proj;
            cameraWorldPos = Matrix4x4.Invert(view, out Matrix4x4 invView)
                ? new Vector3(invView.M41, invView.M42, invView.M43)
                : Vector3.Zero;
            return true;
        }

        Vector3 pos = new((float)cam.Position.X, (float)cam.Position.Y, (float)cam.Position.Z);
        Vector3 look = new((float)cam.LookDirection.X, (float)cam.LookDirection.Y, (float)cam.LookDirection.Z);
        Vector3 up = new((float)cam.UpDirection.X, (float)cam.UpDirection.Y, (float)cam.UpDirection.Z);

        float lookLen = look.Length();
        if (lookLen < 1e-6f)
        {
            look = new Vector3(0f, 0f, -1f);
        }
        else
        {
            look /= lookLen;
        }

        // WPF right-handed camera basis: zAxis points opposite LookDirection (+Z toward viewer).
        Vector3 zAxis = -look;
        Vector3 xAxis = Vector3.Cross(up, zAxis);
        float xLen = xAxis.Length();
        if (xLen < 1e-6f)
        {
            Vector3 fallbackUp = MathF.Abs(zAxis.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX;
            xAxis = Vector3.Cross(fallbackUp, zAxis);
            xLen = xAxis.Length();
            if (xLen < 1e-6f)
            {
                viewProj = Matrix4x4.Identity;
                cameraWorldPos = pos;
                return false;
            }
        }
        xAxis /= xLen;
        Vector3 yAxis = Vector3.Cross(zAxis, xAxis);

        // Row-vector view matrix: v_cam = [v_world, 1] * view
        view = new Matrix4x4(
            xAxis.X, yAxis.X, zAxis.X, 0f,
            xAxis.Y, yAxis.Y, zAxis.Y, 0f,
            xAxis.Z, yAxis.Z, zAxis.Z, 0f,
            -Vector3.Dot(xAxis, pos), -Vector3.Dot(yAxis, pos), -Vector3.Dot(zAxis, pos), 1f);

        cameraWorldPos = pos;
        if (cam.HasTransform)
        {
            Matrix4x4 camTx = ToMatrix4x4(cam.Transform);
            if (Matrix4x4.Invert(camTx, out Matrix4x4 invCamTx))
            {
                view = invCamTx * view;
                cameraWorldPos = Vector3.Transform(pos, camTx);
            }
        }

        float near = double.IsFinite(cam.NearPlaneDistance) && cam.NearPlaneDistance > 1e-4
            ? (float)cam.NearPlaneDistance
            : 0.125f;
        bool infiniteFar = double.IsPositiveInfinity(cam.FarPlaneDistance) ||
                           !double.IsFinite(cam.FarPlaneDistance) ||
                           cam.FarPlaneDistance > 1e7;
        float far = infiniteFar ? 100000f : MathF.Max(near + 1e-3f, (float)cam.FarPlaneDistance);

        if (cam.Kind == PortableViewport3DCameraKind.Orthographic)
        {
            float w = double.IsFinite(cam.Width) && cam.Width > 1e-5 ? (float)cam.Width : 2f;
            float h = w / aspectRatio;
            float dz = 1f / (near - far);
            // Maps camera -Z in [-near, -far] to NDC z in [0, 1]
            proj = new Matrix4x4(
                2f / w, 0f, 0f, 0f,
                0f, 2f / h, 0f, 0f,
                0f, 0f, dz, 0f,
                0f, 0f, near * dz, 1f);
        }
        else
        {
            // WPF PerspectiveCamera.FieldOfView is HORIZONTAL field of view in degrees!
            double fovDeg = double.IsFinite(cam.FieldOfView) && cam.FieldOfView > 0.1 && cam.FieldOfView < 179.5
                ? cam.FieldOfView
                : 45.0;
            float xScale = (float)(1.0 / Math.Tan(fovDeg * (Math.PI / 360.0)));
            float yScale = xScale * aspectRatio;
            float zScale = infiniteFar ? -1f : far / (near - far);
            float zOffset = infiniteFar ? -near : (near * far) / (near - far);
            // Right-handed projection: w_clip = -z_cam, z_ndc in [0, 1] for z_cam in [-near, -far].
            proj = new Matrix4x4(
                xScale, 0f, 0f, 0f,
                0f, yScale, 0f, 0f,
                0f, 0f, zScale, -1f,
                0f, 0f, zOffset, 0f);
        }

        viewProj = view * proj;
        return true;
    }

    private static LightEval[] BuildLights(PortableViewport3DScene scene, out Vector3 ambientSum)
    {
        ambientSum = Vector3.Zero;
        if (scene.Lights is not { Length: > 0 })
        {
            ambientSum = new Vector3(
                (float)(scene.AmbientColor.X * scene.AmbientIntensity),
                (float)(scene.AmbientColor.Y * scene.AmbientIntensity),
                (float)(scene.AmbientColor.Z * scene.AmbientIntensity));
            Vector3 d = new((float)scene.LightDirection.X, (float)scene.LightDirection.Y, (float)scene.LightDirection.Z);
            float dLen = d.Length();
            d = dLen > 1e-6f ? -(d / dLen) : Vector3.Normalize(new Vector3(0.4f, 0.7f, 0.6f));
            float intensity = (float)Math.Clamp(scene.LightIntensity, 0.0, 2.0);
            return
            [
                new LightEval
                {
                    Kind = PortableViewport3DLightKind.Directional,
                    Color = new Vector3(intensity, intensity, intensity),
                    DirectionToLight = d,
                }
            ];
        }

        List<LightEval> list = new(scene.Lights.Length);
        for (int i = 0; i < scene.Lights.Length; i++)
        {
            PortableViewport3DLight src = scene.Lights[i];
            Vector3 col = new((float)src.Color.R, (float)src.Color.G, (float)src.Color.B);
            if (src.Kind == PortableViewport3DLightKind.Ambient)
            {
                ambientSum += col;
                continue;
            }

            Vector3 dir = new((float)src.Direction.X, (float)src.Direction.Y, (float)src.Direction.Z);
            float dirLen = dir.Length();
            Vector3 unitDir = dirLen > 1e-6f ? dir / dirLen : new Vector3(0f, 0f, -1f);
            float range = double.IsFinite(src.Range) && src.Range > 0 ? (float)src.Range : float.PositiveInfinity;
            float rangeSq = float.IsFinite(range) ? range * range : float.PositiveInfinity;
            float cosInner = MathF.Cos((float)(Math.Clamp(src.InnerConeAngle, 0.0, 180.0) * (Math.PI / 360.0)));
            float cosOuter = MathF.Cos((float)(Math.Clamp(src.OuterConeAngle, 0.0, 180.0) * (Math.PI / 360.0)));

            list.Add(new LightEval
            {
                Kind = src.Kind,
                Color = col,
                DirectionToLight = -unitDir,
                SpotAxis = unitDir,
                Position = new Vector3((float)src.Position.X, (float)src.Position.Y, (float)src.Position.Z),
                RangeSq = rangeSq,
                AttConst = (float)Math.Max(0.0, src.ConstantAttenuation),
                AttLin = (float)Math.Max(0.0, src.LinearAttenuation),
                AttQuad = (float)Math.Max(0.0, src.QuadraticAttenuation),
                CosInner = cosInner,
                CosOuter = MathF.Min(cosInner, cosOuter),
            });
        }
        return list.ToArray();
    }

    private ResolvedLayer[] ResolveMaterialLayers(
        PortableViewport3DMesh mesh,
        ILibreWpfResourceResolver? resourceResolver,
        out bool isTranslucent)
    {
        isTranslucent = mesh.Opacity < 0.995;
        if (mesh.Materials is not { Length: > 0 })
        {
            Vector4 dc = new(
                (float)mesh.DiffuseColor.R,
                (float)mesh.DiffuseColor.G,
                (float)mesh.DiffuseColor.B,
                (float)(mesh.DiffuseColor.A * mesh.Opacity));
            if (dc.W < 0.995f) isTranslucent = true;
            return
            [
                new ResolvedLayer(
                    PortableViewport3DMaterialKind.Diffuse,
                    dc,
                    new Vector3((float)mesh.AmbientColor.X, (float)mesh.AmbientColor.Y, (float)mesh.AmbientColor.Z),
                    (float)Math.Max(1.0, mesh.Shininess),
                    brush: null,
                    tileBrush: null,
                    texture: null)
            ];
        }

        ResolvedLayer[] layers = new ResolvedLayer[mesh.Materials.Length];
        for (int i = 0; i < mesh.Materials.Length; i++)
        {
            PortableViewport3DMaterial m = mesh.Materials[i];
            Vector4 col = new(
                (float)m.Color.R,
                (float)m.Color.G,
                (float)m.Color.B,
                (float)m.Color.A);
            CachedTexture? tex = null;

            if (m.TileBrush is { } tb)
            {
                if (tb.Opacity < 0.995) isTranslucent = true;
                tex = ResolveTileBrushTexture(tb, resourceResolver, out bool texHasAlpha);
                if (texHasAlpha) isTranslucent = true;
            }
            else if (m.Brush is { } br)
            {
                if (br.Opacity < 0.995) isTranslucent = true;
                if (br.Kind == PortableBrushKind.SolidColor && br.Color.A < 255) isTranslucent = true;
                else if (br.GradientStops is { Length: > 0 })
                {
                    for (int s = 0; s < br.GradientStops.Length; s++)
                    {
                        if (br.GradientStops[s].Color.A < 255)
                        {
                            isTranslucent = true;
                            break;
                        }
                    }
                }
            }
            else if (col.W < 0.995f)
            {
                isTranslucent = true;
            }

            layers[i] = new ResolvedLayer(
                m.Kind,
                col,
                new Vector3((float)m.AmbientColor.X, (float)m.AmbientColor.Y, (float)m.AmbientColor.Z),
                (float)Math.Clamp(m.SpecularPower, 1.0, 256.0),
                m.Brush,
                m.TileBrush,
                tex);
        }
        return layers;
    }

    private CachedTexture? ResolveTileBrushTexture(
        PortableTileBrush tb,
        ILibreWpfResourceResolver? resourceResolver,
        out bool hasTransparency)
    {
        hasTransparency = false;
        object? content = tb.Content;
        if (content is null)
        {
            return null;
        }

        if (tb.Kind == PortableTileBrushKind.Image &&
            content is IPortableBitmapSourcePixelsSource pixelsSource)
        {
            if (_textureCache.TryGetValue(content, out CachedTexture? cached) &&
                content is not IPortableInvalidationSource)
            {
                cached.LastFrame = _frameCounter;
                hasTransparency = TextureHasAlpha(cached.Rgba);
                return cached;
            }

            if (pixelsSource.TryGetPortableBitmapSourcePixels(out PortableBitmapSourcePixels pixels) &&
                pixels.Width > 0 && pixels.Height > 0 && pixels.Pixels.Length > 0)
            {
                byte[] rgba = ConvertPortablePixelsToRgba8(pixels, out hasTransparency);
                var entry = new CachedTexture
                {
                    Rgba = rgba,
                    Width = pixels.Width,
                    Height = pixels.Height,
                    LastFrame = _frameCounter,
                };
                _textureCache[content] = entry;
                return entry;
            }
        }

        if ((tb.Kind == PortableTileBrushKind.Visual || tb.Kind == PortableTileBrushKind.Drawing) &&
            resourceResolver is not null)
        {
            const uint texSize = 256u;
            if (!_textureCache.TryGetValue(content, out CachedTexture? cached))
            {
                cached = new CachedTexture
                {
                    Rgba = new byte[texSize * texSize * 4],
                    Width = (int)texSize,
                    Height = (int)texSize,
                };
                _textureCache[content] = cached;
            }
            if (cached.LastFrame != _frameCounter)
            {
                if (resourceResolver.TryRenderVisualToRgba(content, texSize, texSize, cached.Rgba))
                {
                    cached.LastFrame = _frameCounter;
                }
            }
            hasTransparency = TextureHasAlpha(cached.Rgba);
            return cached;
        }

        return null;
    }

    private static bool TextureHasAlpha(byte[] rgba)
    {
        int step = Math.Max(4, (rgba.Length / 256) & ~3);
        for (int i = 3; i < rgba.Length; i += step)
        {
            if (rgba[i] < 252) return true;
        }
        return false;
    }

    private static byte[] ConvertPortablePixelsToRgba8(PortableBitmapSourcePixels src, out bool hasTransparency)
    {
        hasTransparency = false;
        int w = src.Width;
        int h = src.Height;
        int srcStride = src.Stride > 0 ? src.Stride : w * 4;
        byte[] dst = new byte[w * h * 4];
        ReadOnlySpan<byte> s = src.Pixels;
        PortablePbgra32Color[] palette = src.Palette;

        for (int y = 0; y < h; y++)
        {
            int sr = y * srcStride;
            int dr = y * w * 4;
            switch (src.Format)
            {
                case PortablePixelDataFormat.Bgra32:
                    for (int x = 0; x < w; x++)
                    {
                        int si = sr + x * 4;
                        int di = dr + x * 4;
                        if (si + 3 >= s.Length) break;
                        byte a = s[si + 3];
                        if (a < 252) hasTransparency = true;
                        dst[di] = s[si + 2];
                        dst[di + 1] = s[si + 1];
                        dst[di + 2] = s[si];
                        dst[di + 3] = a;
                    }
                    break;
                case PortablePixelDataFormat.Pbgra32:
                    for (int x = 0; x < w; x++)
                    {
                        int si = sr + x * 4;
                        int di = dr + x * 4;
                        if (si + 3 >= s.Length) break;
                        byte a = s[si + 3];
                        if (a == 0)
                        {
                            hasTransparency = true;
                        }
                        else if (a == 255)
                        {
                            dst[di] = s[si + 2];
                            dst[di + 1] = s[si + 1];
                            dst[di + 2] = s[si];
                            dst[di + 3] = 255;
                        }
                        else
                        {
                            hasTransparency = true;
                            dst[di] = (byte)Math.Min(255, (s[si + 2] * 255 + (a >> 1)) / a);
                            dst[di + 1] = (byte)Math.Min(255, (s[si + 1] * 255 + (a >> 1)) / a);
                            dst[di + 2] = (byte)Math.Min(255, (s[si] * 255 + (a >> 1)) / a);
                            dst[di + 3] = a;
                        }
                    }
                    break;
                case PortablePixelDataFormat.Bgr32:
                    for (int x = 0; x < w; x++)
                    {
                        int si = sr + x * 4;
                        int di = dr + x * 4;
                        if (si + 2 >= s.Length) break;
                        dst[di] = s[si + 2];
                        dst[di + 1] = s[si + 1];
                        dst[di + 2] = s[si];
                        dst[di + 3] = 255;
                    }
                    break;
                case PortablePixelDataFormat.Bgr24:
                    for (int x = 0; x < w; x++)
                    {
                        int si = sr + x * 3;
                        int di = dr + x * 4;
                        if (si + 2 >= s.Length) break;
                        dst[di] = s[si + 2];
                        dst[di + 1] = s[si + 1];
                        dst[di + 2] = s[si];
                        dst[di + 3] = 255;
                    }
                    break;
                case PortablePixelDataFormat.Rgb24:
                    for (int x = 0; x < w; x++)
                    {
                        int si = sr + x * 3;
                        int di = dr + x * 4;
                        if (si + 2 >= s.Length) break;
                        dst[di] = s[si];
                        dst[di + 1] = s[si + 1];
                        dst[di + 2] = s[si + 2];
                        dst[di + 3] = 255;
                    }
                    break;
                case PortablePixelDataFormat.Indexed8:
                    for (int x = 0; x < w; x++)
                    {
                        int si = sr + x;
                        int di = dr + x * 4;
                        if (si >= s.Length) break;
                        int idx = s[si];
                        if (palette is not null && idx < palette.Length)
                        {
                            PortablePbgra32Color c = palette[idx];
                            if (c.A < 252) hasTransparency = true;
                            dst[di] = c.R;
                            dst[di + 1] = c.G;
                            dst[di + 2] = c.B;
                            dst[di + 3] = c.A;
                        }
                        else
                        {
                            dst[di] = dst[di + 1] = dst[di + 2] = (byte)idx;
                            dst[di + 3] = 255;
                        }
                    }
                    break;
                default:
                    for (int x = 0; x < w; x++)
                    {
                        int di = dr + x * 4;
                        dst[di] = dst[di + 1] = dst[di + 2] = 200;
                        dst[di + 3] = 255;
                    }
                    break;
            }
        }
        return dst;
    }

    private void RasterizeMesh(
        PortableViewport3DMesh mesh,
        ResolvedLayer[] layers,
        in Matrix4x4 viewProj,
        in Vector3 cameraWorldPos,
        LightEval[] lights,
        in Vector3 ambientSum,
        bool isTranslucent)
    {
        Matrix4x4 model = ToMatrix4x4(mesh.ModelTransform);
        Matrix4x4 mvp = model * viewProj;

        // Compute inverse-transpose for transforming normals accurately under non-uniform scale.
        Matrix4x4 normalMat;
        if (Matrix4x4.Invert(model, out Matrix4x4 invModel))
        {
            normalMat = Matrix4x4.Transpose(invModel);
        }
        else
        {
            normalMat = model;
        }

        // Determinant sign flips triangle winding when mirrored by negative scale.
        float det3 =
            model.M11 * (model.M22 * model.M33 - model.M23 * model.M32) -
            model.M12 * (model.M21 * model.M33 - model.M23 * model.M31) +
            model.M13 * (model.M21 * model.M32 - model.M22 * model.M31);
        bool flipWinding = (det3 < 0f) ^ mesh.IsBackFace;
        float normalSign = mesh.IsBackFace ? -1f : 1f;

        PortableVector3[] positions = mesh.Positions;
        PortableVector3[] normals = mesh.Normals;
        PortablePoint[] uvs = mesh.TextureCoordinates;
        int[] indices = mesh.Indices;
        int vCount = positions.Length;

        Span<ClipVertex> polyBufA = stackalloc ClipVertex[8];
        Span<ClipVertex> polyBufB = stackalloc ClipVertex[8];

        for (int t = 0; t + 2 < indices.Length; t += 3)
        {
            int i0 = indices[t];
            int i1 = indices[t + 1];
            int i2 = indices[t + 2];
            if ((uint)i0 >= (uint)vCount || (uint)i1 >= (uint)vCount || (uint)i2 >= (uint)vCount)
            {
                continue;
            }

            Vector3 p0 = ToVec3(positions[i0]);
            Vector3 p1 = ToVec3(positions[i1]);
            Vector3 p2 = ToVec3(positions[i2]);

            Vector3 w0 = Vector3.Transform(p0, model);
            Vector3 w1 = Vector3.Transform(p1, model);
            Vector3 w2 = Vector3.Transform(p2, model);

            Vector3 n0, n1, n2;
            if (normals.Length >= vCount)
            {
                n0 = TransformNormal(ToVec3(normals[i0]), normalMat, normalSign);
                n1 = TransformNormal(ToVec3(normals[i1]), normalMat, normalSign);
                n2 = TransformNormal(ToVec3(normals[i2]), normalMat, normalSign);
            }
            else
            {
                Vector3 faceN = Vector3.Cross(w1 - w0, w2 - w0);
                float fl = faceN.Length();
                faceN = fl > 1e-7f ? (faceN / fl) * normalSign : Vector3.UnitZ * normalSign;
                n0 = n1 = n2 = faceN;
            }

            Vector4 c0 = Vector4.Transform(new Vector4(p0, 1f), mvp);
            Vector4 c1 = Vector4.Transform(new Vector4(p1, 1f), mvp);
            Vector4 c2 = Vector4.Transform(new Vector4(p2, 1f), mvp);

            // Trivial reject completely behind near plane or outside frustum
            if ((c0.Z < 0f && c1.Z < 0f && c2.Z < 0f) ||
                (c0.W <= 1e-6f && c1.W <= 1e-6f && c2.W <= 1e-6f) ||
                (c0.X < -c0.W && c1.X < -c1.W && c2.X < -c2.W) ||
                (c0.X > c0.W && c1.X > c1.W && c2.X > c2.W) ||
                (c0.Y < -c0.W && c1.Y < -c1.W && c2.Y < -c2.W) ||
                (c0.Y > c0.W && c1.Y > c1.W && c2.Y > c2.W))
            {
                continue;
            }

            polyBufA[0] = new ClipVertex
            {
                Clip = c0, WorldPos = w0, WorldNormal = n0,
                U = i0 < uvs.Length ? (float)uvs[i0].X : 0f,
                V = i0 < uvs.Length ? (float)uvs[i0].Y : 0f,
            };
            polyBufA[1] = new ClipVertex
            {
                Clip = c1, WorldPos = w1, WorldNormal = n1,
                U = i1 < uvs.Length ? (float)uvs[i1].X : 0f,
                V = i1 < uvs.Length ? (float)uvs[i1].Y : 0f,
            };
            polyBufA[2] = new ClipVertex
            {
                Clip = c2, WorldPos = w2, WorldNormal = n2,
                U = i2 < uvs.Length ? (float)uvs[i2].X : 0f,
                V = i2 < uvs.Length ? (float)uvs[i2].Y : 0f,
            };

            int polyCount = ClipAgainstNearPlane(polyBufA, 3, polyBufB);
            if (polyCount < 3)
            {
                continue;
            }

            for (int f = 1; f + 1 < polyCount; f++)
            {
                RasterizeClippedTriangle(
                    in polyBufB[0],
                    in polyBufB[f],
                    in polyBufB[f + 1],
                    flipWinding,
                    layers,
                    cameraWorldPos,
                    lights,
                    ambientSum,
                    isTranslucent);
            }
        }
    }

    private static int ClipAgainstNearPlane(ReadOnlySpan<ClipVertex> input, int count, Span<ClipVertex> output)
    {
        // Near plane condition: z >= 0 and w > 1e-5
        int outCount = 0;
        for (int i = 0; i < count; i++)
        {
            ClipVertex a = input[i];
            ClipVertex b = input[(i + 1) % count];
            float da = a.Clip.Z;
            float db = b.Clip.Z;
            bool inA = da >= 0f && a.Clip.W > 1e-5f;
            bool inB = db >= 0f && b.Clip.W > 1e-5f;

            if (inA)
            {
                if (outCount < output.Length) output[outCount++] = a;
            }
            if (inA != inB)
            {
                float denom = da - db;
                float t = MathF.Abs(denom) > 1e-7f ? Math.Clamp(da / denom, 0f, 1f) : 0.5f;
                ClipVertex inter = new()
                {
                    Clip = Vector4.Lerp(a.Clip, b.Clip, t),
                    WorldPos = Vector3.Lerp(a.WorldPos, b.WorldPos, t),
                    WorldNormal = Vector3.Lerp(a.WorldNormal, b.WorldNormal, t),
                    U = a.U + (b.U - a.U) * t,
                    V = a.V + (b.V - a.V) * t,
                };
                if (outCount < output.Length) output[outCount++] = inter;
            }
        }
        return outCount;
    }

    private void RasterizeClippedTriangle(
        in ClipVertex v0,
        in ClipVertex v1,
        in ClipVertex v2,
        bool flipWinding,
        ResolvedLayer[] layers,
        in Vector3 cameraWorldPos,
        LightEval[] lights,
        in Vector3 ambientSum,
        bool isTranslucent)
    {
        float invW0 = 1f / MathF.Max(1e-6f, v0.Clip.W);
        float invW1 = 1f / MathF.Max(1e-6f, v1.Clip.W);
        float invW2 = 1f / MathF.Max(1e-6f, v2.Clip.W);

        float halfW = _width * 0.5f;
        float halfH = _height * 0.5f;

        float sx0 = (v0.Clip.X * invW0 + 1f) * halfW;
        float sy0 = (1f - v0.Clip.Y * invW0) * halfH;
        float sz0 = v0.Clip.Z * invW0;

        float sx1 = (v1.Clip.X * invW1 + 1f) * halfW;
        float sy1 = (1f - v1.Clip.Y * invW1) * halfH;
        float sz1 = v1.Clip.Z * invW1;

        float sx2 = (v2.Clip.X * invW2 + 1f) * halfW;
        float sy2 = (1f - v2.Clip.Y * invW2) * halfH;
        float sz2 = v2.Clip.Z * invW2;

        // Screen-space signed area (Y goes downward, so CCW in NDC has area < 0).
        float area = (sx1 - sx0) * (sy2 - sy0) - (sy1 - sy0) * (sx2 - sx0);
        if (MathF.Abs(area) < 1e-4f)
        {
            return;
        }

        // Backface culling: front faces have area < 0 unless flipWinding is set.
        if (!flipWinding)
        {
            if (area > 0f) return;
        }
        else
        {
            if (area < 0f) return;
        }

        int minX = Math.Max(0, (int)MathF.Floor(MathF.Min(sx0, MathF.Min(sx1, sx2))));
        int maxX = Math.Min(_width - 1, (int)MathF.Ceiling(MathF.Max(sx0, MathF.Max(sx1, sx2))));
        int minY = Math.Max(0, (int)MathF.Floor(MathF.Min(sy0, MathF.Min(sy1, sy2))));
        int maxY = Math.Min(_height - 1, (int)MathF.Ceiling(MathF.Max(sy0, MathF.Max(sy1, sy2))));
        if (minX > maxX || minY > maxY)
        {
            return;
        }

        float invArea = 1f / area;

        // Perspective-correct attributes multiplied by invW
        float u0w = v0.U * invW0, v0w = v0.V * invW0;
        float u1w = v1.U * invW1, v1w = v1.V * invW1;
        float u2w = v2.U * invW2, v2w = v2.V * invW2;

        Vector3 wp0w = v0.WorldPos * invW0;
        Vector3 wp1w = v1.WorldPos * invW1;
        Vector3 wp2w = v2.WorldPos * invW2;

        Vector3 wn0w = v0.WorldNormal * invW0;
        Vector3 wn1w = v1.WorldNormal * invW1;
        Vector3 wn2w = v2.WorldNormal * invW2;

        // Edge step deltas
        float dx12 = sx2 - sx1, dy12 = sy2 - sy1;
        float dx20 = sx0 - sx2, dy20 = sy0 - sy2;
        float dx01 = sx1 - sx0, dy01 = sy1 - sy0;

        for (int py = minY; py <= maxY; py++)
        {
            float cy = py + 0.5f;
            int rowIdx = py * _width;

            for (int px = minX; px <= maxX; px++)
            {
                float cx = px + 0.5f;

                float e0 = (cy - sy1) * dx12 - (cx - sx1) * dy12;
                float e1 = (cy - sy2) * dx20 - (cx - sx2) * dy20;
                float e2 = (cy - sy0) * dx01 - (cx - sx0) * dy01;

                // Normalize signs by invArea so b0, b1, b2 >= 0 inside triangle regardless of winding orientation.
                float b0 = e0 * invArea;
                float b1 = e1 * invArea;
                float b2 = e2 * invArea;
                if (b0 < -1e-4f || b1 < -1e-4f || b2 < -1e-4f)
                {
                    continue;
                }

                float depth = b0 * sz0 + b1 * sz1 + b2 * sz2;
                if (depth < 0f || depth > 1f)
                {
                    continue;
                }

                int idx = rowIdx + px;
                if (depth >= _depthBuffer[idx])
                {
                    continue;
                }

                float invW = b0 * invW0 + b1 * invW1 + b2 * invW2;
                if (invW <= 1e-7f)
                {
                    continue;
                }
                float w = 1f / invW;

                float u = (b0 * u0w + b1 * u1w + b2 * u2w) * w;
                float v = (b0 * v0w + b1 * v1w + b2 * v2w) * w;
                Vector3 worldPos = (b0 * wp0w + b1 * wp1w + b2 * wp2w) * w;
                Vector3 normal = (b0 * wn0w + b1 * wn1w + b2 * wn2w) * w;
                float nLen = normal.Length();
                if (nLen > 1e-6f) normal /= nLen;

                Vector4 shaded = ShadeFragment(layers, u, v, worldPos, normal, cameraWorldPos, lights, ambientSum);
                if (shaded.W <= 0.002f)
                {
                    continue;
                }

                int di = idx * 4;
                if (!isTranslucent || shaded.W >= 0.995f)
                {
                    _depthBuffer[idx] = depth;
                    _rgbaBuffer[di + 0] = ToByte(shaded.X);
                    _rgbaBuffer[di + 1] = ToByte(shaded.Y);
                    _rgbaBuffer[di + 2] = ToByte(shaded.Z);
                    _rgbaBuffer[di + 3] = 255;
                }
                else
                {
                    // SrcOver straight-alpha compositing (without polluting depth buffer for transparent particles).
                    float sa = shaded.W;
                    float da = _rgbaBuffer[di + 3] * (1f / 255f);
                    float outA = sa + da * (1f - sa);
                    if (outA > 1e-5f)
                    {
                        float invOutA = 1f / outA;
                        float dr = _rgbaBuffer[di + 0] * (1f / 255f);
                        float dg = _rgbaBuffer[di + 1] * (1f / 255f);
                        float db = _rgbaBuffer[di + 2] * (1f / 255f);
                        _rgbaBuffer[di + 0] = ToByte((shaded.X * sa + dr * da * (1f - sa)) * invOutA);
                        _rgbaBuffer[di + 1] = ToByte((shaded.Y * sa + dg * da * (1f - sa)) * invOutA);
                        _rgbaBuffer[di + 2] = ToByte((shaded.Z * sa + db * da * (1f - sa)) * invOutA);
                        _rgbaBuffer[di + 3] = ToByte(outA);
                    }
                }
            }
        }
    }

    private static Vector4 ShadeFragment(
        ResolvedLayer[] layers,
        float u,
        float v,
        in Vector3 worldPos,
        in Vector3 normal,
        in Vector3 cameraWorldPos,
        LightEval[] lights,
        in Vector3 ambientSum)
    {
        bool needsDiffuseLighting = false;
        bool needsSpecularLighting = false;
        for (int i = 0; i < layers.Length; i++)
        {
            if (layers[i].Kind == PortableViewport3DMaterialKind.Diffuse) needsDiffuseLighting = true;
            else if (layers[i].Kind == PortableViewport3DMaterialKind.Specular) needsSpecularLighting = true;
        }

        Vector3 diffuseLight = Vector3.Zero;
        Vector3 viewDir = Vector3.Zero;
        if (needsSpecularLighting)
        {
            viewDir = cameraWorldPos - worldPos;
            float vl = viewDir.Length();
            viewDir = vl > 1e-6f ? viewDir / vl : Vector3.UnitZ;
        }

        if (needsDiffuseLighting)
        {
            for (int i = 0; i < lights.Length; i++)
            {
                ref readonly LightEval l = ref lights[i];
                if (!TryEvaluateLight(in l, in worldPos, out Vector3 toLight, out Vector3 irradiance))
                {
                    continue;
                }
                float ndl = MathF.Max(0f, Vector3.Dot(normal, toLight));
                if (ndl > 0f)
                {
                    diffuseLight += irradiance * ndl;
                }
            }
        }

        Vector3 outRgb = Vector3.Zero;
        float outAlpha = 0f;

        for (int i = 0; i < layers.Length; i++)
        {
            ref readonly ResolvedLayer layer = ref layers[i];
            Vector4 sample = SampleLayerBrush(in layer, u, v);
            float layerAlpha = sample.W * layer.Color.W;

            Vector3 layerRgb;
            if (layer.Kind == PortableViewport3DMaterialKind.Emissive)
            {
                layerRgb = new Vector3(sample.X * layer.Color.X, sample.Y * layer.Color.Y, sample.Z * layer.Color.Z);
            }
            else if (layer.Kind == PortableViewport3DMaterialKind.Specular)
            {
                Vector3 specLight = Vector3.Zero;
                for (int li = 0; li < lights.Length; li++)
                {
                    ref readonly LightEval l = ref lights[li];
                    if (!TryEvaluateLight(in l, in worldPos, out Vector3 toLight, out Vector3 irradiance))
                    {
                        continue;
                    }
                    if (Vector3.Dot(normal, toLight) <= 0f) continue;
                    Vector3 h = toLight + viewDir;
                    float hl = h.Length();
                    if (hl <= 1e-6f) continue;
                    float ndh = MathF.Max(0f, Vector3.Dot(normal, h / hl));
                    if (ndh > 0f)
                    {
                        specLight += irradiance * MathF.Pow(ndh, layer.SpecularPower);
                    }
                }
                layerRgb = new Vector3(sample.X * layer.Color.X, sample.Y * layer.Color.Y, sample.Z * layer.Color.Z) * specLight;
                // Specular layer adds highlights without erasing underlying alpha
                outRgb += layerRgb * layerAlpha;
                continue;
            }
            else
            {
                // DiffuseMaterial
                Vector3 lit = ambientSum * layer.AmbientColor + diffuseLight;
                layerRgb = new Vector3(sample.X * layer.Color.X, sample.Y * layer.Color.Y, sample.Z * layer.Color.Z) * lit;
            }

            if (i == 0)
            {
                outRgb = layerRgb;
                outAlpha = layerAlpha;
            }
            else
            {
                // MaterialGroup composites subsequent layers over prior passes
                float invA = 1f - layerAlpha;
                outRgb = layerRgb * layerAlpha + outRgb * invA;
                outAlpha = layerAlpha + outAlpha * invA;
            }
        }

        return new Vector4(
            Math.Clamp(outRgb.X, 0f, 1f),
            Math.Clamp(outRgb.Y, 0f, 1f),
            Math.Clamp(outRgb.Z, 0f, 1f),
            Math.Clamp(outAlpha, 0f, 1f));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryEvaluateLight(
        in LightEval light,
        in Vector3 worldPos,
        out Vector3 toLight,
        out Vector3 irradiance)
    {
        if (light.Kind == PortableViewport3DLightKind.Directional)
        {
            toLight = light.DirectionToLight;
            irradiance = light.Color;
            return true;
        }

        Vector3 delta = light.Position - worldPos;
        float distSq = delta.LengthSquared();
        if (distSq > light.RangeSq || distSq < 1e-10f)
        {
            toLight = Vector3.Zero;
            irradiance = Vector3.Zero;
            return false;
        }

        float dist = MathF.Sqrt(distSq);
        toLight = delta / dist;
        float attenDenom = light.AttConst + light.AttLin * dist + light.AttQuad * distSq;
        float atten = attenDenom > 1e-6f ? 1f / attenDenom : 1f;

        if (light.Kind == PortableViewport3DLightKind.Spot)
        {
            float cosTheta = Vector3.Dot(-toLight, light.SpotAxis);
            if (cosTheta < light.CosOuter)
            {
                irradiance = Vector3.Zero;
                return false;
            }
            if (cosTheta < light.CosInner && light.CosInner > light.CosOuter + 1e-5f)
            {
                atten *= (cosTheta - light.CosOuter) / (light.CosInner - light.CosOuter);
            }
        }

        irradiance = light.Color * atten;
        return true;
    }

    private static Vector4 SampleLayerBrush(in ResolvedLayer layer, float u, float v)
    {
        if (layer.Texture is { Width: > 0, Height: > 0 } tex)
        {
            float su = u;
            float sv = v;
            float opacity = 1f;

            if (layer.TileBrush is { } tb)
            {
                opacity = Math.Clamp((float)tb.Opacity, 0f, 1f);
                if (!tb.Viewport.IsEmpty && tb.Viewport.Width > 1e-5 && tb.Viewport.Height > 1e-5)
                {
                    su = (su - (float)tb.Viewport.X) / (float)tb.Viewport.Width;
                    sv = (sv - (float)tb.Viewport.Y) / (float)tb.Viewport.Height;
                }

                // TileMode wrap
                if (tb.TileMode != PortableTileMode.None)
                {
                    su = su - MathF.Floor(su);
                    sv = sv - MathF.Floor(sv);
                }

                // Map into Viewbox (essential for sprite-sheets like roundcornersheet.png!)
                if (!tb.Viewbox.IsEmpty && tb.Viewbox.Width > 1e-5 && tb.Viewbox.Height > 1e-5)
                {
                    if (tb.ViewboxUnits == PortableBrushMappingMode.RelativeToBoundingBox)
                    {
                        su = (float)tb.Viewbox.X + su * (float)tb.Viewbox.Width;
                        sv = (float)tb.Viewbox.Y + sv * (float)tb.Viewbox.Height;
                    }
                    else
                    {
                        su = ((float)tb.Viewbox.X + su * (float)tb.Viewbox.Width) / tex.Width;
                        sv = ((float)tb.Viewbox.Y + sv * (float)tb.Viewbox.Height) / tex.Height;
                    }
                }
            }

            Vector4 sampled = SampleTextureBilinear(tex, su, sv);
            sampled.W *= opacity;
            return sampled;
        }

        if (layer.Brush is { } br)
        {
            float op = Math.Clamp((float)br.Opacity, 0f, 1f);
            if (br.Kind == PortableBrushKind.SolidColor)
            {
                return new Vector4(
                    br.Color.R * (1f / 255f),
                    br.Color.G * (1f / 255f),
                    br.Color.B * (1f / 255f),
                    br.Color.A * (1f / 255f) * op);
            }
            if (br.Kind == PortableBrushKind.LinearGradient && br.GradientStops is { Length: > 0 } lStops)
            {
                float x0 = (float)br.StartPoint.X, y0 = (float)br.StartPoint.Y;
                float x1 = (float)br.EndPoint.X, y1 = (float)br.EndPoint.Y;
                float dx = x1 - x0, dy = y1 - y0;
                float lenSq = dx * dx + dy * dy;
                float t = lenSq > 1e-6f ? ((u - x0) * dx + (v - y0) * dy) / lenSq : 0f;
                Vector4 c = SampleGradientStops(lStops, t, br.SpreadMethod);
                c.W *= op;
                return c;
            }
            if (br.Kind == PortableBrushKind.RadialGradient && br.GradientStops is { Length: > 0 } rStops)
            {
                float cx = (float)br.Center.X, cy = (float)br.Center.Y;
                float rx = MathF.Max(1e-5f, (float)br.RadiusX);
                float ry = MathF.Max(1e-5f, (float)br.RadiusY);
                float dx = (u - cx) / rx;
                float dy = (v - cy) / ry;
                float t = MathF.Sqrt(dx * dx + dy * dy);
                Vector4 c = SampleGradientStops(rStops, t, br.SpreadMethod);
                c.W *= op;
                return c;
            }
        }

        return Vector4.One;
    }

    private static Vector4 SampleGradientStops(
        PortableGradientStop[] stops,
        float t,
        PortableGradientSpreadMethod spread)
    {
        if (spread == PortableGradientSpreadMethod.Repeat)
        {
            t -= MathF.Floor(t);
        }
        else if (spread == PortableGradientSpreadMethod.Reflect)
        {
            float m = MathF.Abs(t) % 2f;
            t = m > 1f ? 2f - m : m;
        }
        else
        {
            t = Math.Clamp(t, 0f, 1f);
        }

        if (stops.Length == 1 || t <= stops[0].Offset)
        {
            return ToColorVec4(stops[0].Color);
        }
        for (int i = 1; i < stops.Length; i++)
        {
            float o1 = (float)stops[i].Offset;
            if (t <= o1)
            {
                float o0 = (float)stops[i - 1].Offset;
                float span = o1 - o0;
                float frac = span > 1e-6f ? (t - o0) / span : 0f;
                return Vector4.Lerp(ToColorVec4(stops[i - 1].Color), ToColorVec4(stops[i].Color), frac);
            }
        }
        return ToColorVec4(stops[^1].Color);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector4 SampleTextureBilinear(CachedTexture tex, float u, float v)
    {
        float fx = Math.Clamp(u, 0f, 1f) * (tex.Width - 1);
        float fy = Math.Clamp(v, 0f, 1f) * (tex.Height - 1);
        int x0 = (int)fx;
        int y0 = (int)fy;
        int x1 = Math.Min(tex.Width - 1, x0 + 1);
        int y1 = Math.Min(tex.Height - 1, y0 + 1);
        float tx = fx - x0;
        float ty = fy - y0;

        byte[] data = tex.Rgba;
        int i00 = (y0 * tex.Width + x0) * 4;
        int i10 = (y0 * tex.Width + x1) * 4;
        int i01 = (y1 * tex.Width + x0) * 4;
        int i11 = (y1 * tex.Width + x1) * 4;

        float w00 = (1f - tx) * (1f - ty) * (1f / 255f);
        float w10 = tx * (1f - ty) * (1f / 255f);
        float w01 = (1f - tx) * ty * (1f / 255f);
        float w11 = tx * ty * (1f / 255f);

        return new Vector4(
            data[i00] * w00 + data[i10] * w10 + data[i01] * w01 + data[i11] * w11,
            data[i00 + 1] * w00 + data[i10 + 1] * w10 + data[i01 + 1] * w01 + data[i11 + 1] * w11,
            data[i00 + 2] * w00 + data[i10 + 2] * w10 + data[i01 + 2] * w01 + data[i11 + 2] * w11,
            data[i00 + 3] * w00 + data[i10 + 3] * w10 + data[i01 + 3] * w01 + data[i11 + 3] * w11);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 ToVec3(in PortableVector3 v) => new((float)v.X, (float)v.Y, (float)v.Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector4 ToColorVec4(in PortableColor c)
        => new(c.R * (1f / 255f), c.G * (1f / 255f), c.B * (1f / 255f), c.A * (1f / 255f));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 TransformNormal(in Vector3 n, in Matrix4x4 normalMat, float sign)
    {
        Vector3 r = new(
            n.X * normalMat.M11 + n.Y * normalMat.M21 + n.Z * normalMat.M31,
            n.X * normalMat.M12 + n.Y * normalMat.M22 + n.Z * normalMat.M32,
            n.X * normalMat.M13 + n.Y * normalMat.M23 + n.Z * normalMat.M33);
        float len = r.Length();
        return len > 1e-6f ? (r / len) * sign : Vector3.UnitZ * sign;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ToByte(float v) => (byte)Math.Clamp((int)(v * 255f + 0.5f), 0, 255);
}
