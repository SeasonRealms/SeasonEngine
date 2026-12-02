// Copyright (c) SeasonEngine and contributors.
// Licensed under the MIT License.
// https://github.com/SeasonRealms/SeasonEngine

using Season.Platforms.Shared.LinuxAndroid.Vulkan;
using VkTexture = Season.Platforms.Shared.LinuxAndroid.Vulkan.Texture;
using FontFace = global::Season.Fonts.Font;

namespace Season.Platforms.Shared.LinuxAndroid;

internal unsafe partial class Graphics
{
    readonly object _immediateSync = new();
    ImmediateBackend? _immediate2D;
    bool _immediateClosed;

    public IImmediate2DBackend Immediate2D
    {
        get
        {
            lock (_immediateSync)
            {
                ObjectDisposedException.ThrowIf(_immediateClosed, this);
                return _immediate2D ??= new ImmediateBackend(this);
            }
        }
    }

    internal void DisposeImmediate2D()
    {
        // Same lock order as loading: resize/upload gate, then backend lifetime.
        BaseApp.ResizeSemaphore.Wait();
        try
        {
            lock (_immediateSync)
            {
                _immediateClosed = true;
                _immediate2D?.Dispose();
            }
        }
        finally { BaseApp.ResizeSemaphore.Release(); }
    }

    sealed class ImmediateBackend(Graphics owner) : IImmediate2DBackend
    {
        // Must match the other immediate backends so one baked raster serves every 2D display size.
        const int RasterSize = 48;
        readonly object _lifetime = new();
        readonly HashSet<ImageLease> _leases = new();
        readonly Dictionary<string, int> _prewarmCursors = new();
        readonly List<(VkTexture Texture, Draw2DConstants Constants)> _quads = new(256);
        readonly List<Silk.NET.Vulkan.DescriptorSet> _sets = new(256);
        Draw2DPipeline? _pipeline;
        Draw2D? _prepared;
        bool _submitted, _disposed;

        public Vector2 OutputSize => new(Vulkan.Device.SwapChain.Extent.Width, Vulkan.Device.SwapChain.Extent.Height);

        public Image2D LoadImage(string name, Vector2 designSize)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            Rect2D.ValidateSize(designSize);
            if (Vulkan.Device.InRenderPass) throw new InvalidOperationException("Load images before rendering.");
            BaseApp.ResizeSemaphore.Wait();
            try
            {
                // _lifetime is not part of the render-thread lock order: only LoadImage, Release and Dispose take it,
                // and no frame path ever does, so waiting for the GPU gate inside it cannot close a cycle.
                lock (_lifetime)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    VkTexture texture;
                    bool created = false;
                    lock (owner.DictionaryVKTexture)
                    {
                        if (owner.DictionaryVKTexture.TryGetValue(name, out var existing))
                        {
                            texture = existing;
                            texture.AddRef();
                        }
                        else
                        {
                            using var decoder = DecodeImageFromPath(name)
                                ?? throw new FileNotFoundException("Cannot load immediate 2D image.", name);
                            texture = VkTexture.CreateFromDecoder(decoder);
                            texture.Name = name;
                            created = true;
                        }
                    }

                    // Upload outside the dictionary lock. ExecuteUpload takes the GPU gate, and the render thread
                    // holds that gate while it resolves textures under this same lock, so uploading inside it is a
                    // lock-order inversion that deadlocks as soon as a frame is in flight.
                    if (created)
                    {
                        try { owner.ExecuteUpload(); }
                        catch
                        {
                            // Staging allocation can fail before Execute enters its cleanup block. By then Execute may
                            // already have detached the queue, in which case RemoveTask is a no-op and the texture is
                            // simply never drawn.
                            Vulkan.Device.TextureUploadBatch.RemoveTask(texture);
                            texture.Dispose();
                            throw;
                        }

                        lock (owner.DictionaryVKTexture)
                        {
                            // Register only after the upload succeeded, matching the original ordering. Another
                            // thread may have registered the same name meanwhile; keep that one and drop this copy.
                            if (owner.DictionaryVKTexture.TryGetValue(name, out var raced))
                            {
                                texture.Dispose();
                                texture = raced;
                                texture.AddRef();
                            }
                            else
                            {
                                owner.DictionaryVKTexture.Add(name, texture);
                            }
                        }
                    }
                    var lease = new ImageLease(this, name, texture);
                    try
                    {
                        var image = new Image2D(name, designSize, lease);
                        _leases.Add(lease);
                        return image;
                    }
                    catch { Release(lease); throw; }
                }
            }
            finally { BaseApp.ResizeSemaphore.Release(); }
        }

        public Image2D LoadImage(Season.Basic.INativeImageDecoder pixels, string name, Vector2 designSize)
        {
            ArgumentNullException.ThrowIfNull(pixels);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            Rect2D.ValidateSize(designSize);
            if (Vulkan.Device.InRenderPass) throw new InvalidOperationException("Load images before rendering.");
            BaseApp.ResizeSemaphore.Wait();
            try
            {
                lock (_lifetime)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    // Not registered in DictionaryVKTexture: DynamicTextureCache is the only cache layer.
                    var texture = VkTexture.CreateFromDecoder(pixels);
                    texture.Name = name;
                    // Upload outside the dictionary lock, matching the path overload above: ExecuteUpload
                    // takes the GPU gate and the frame thread holds it while resolving textures.
                    try { owner.ExecuteUpload(); }
                    catch
                    {
                        Vulkan.Device.TextureUploadBatch.RemoveTask(texture);
                        texture.Dispose();
                        throw;
                    }

                    var lease = new ImageLease(this, name, texture);
                    try
                    {
                        var image = new Image2D(name, designSize, lease);
                        _leases.Add(lease);
                        return image;
                    }
                    catch { Release(lease); throw; }
                }
            }
            finally
            {
                // Vulkan's CreateFromDecoder does not consume the decoder; release it here so the
                // "backend takes ownership" contract matches the Windows overload.
                pixels.Dispose();
                BaseApp.ResizeSemaphore.Release();
            }
        }

        public int PrewarmGlyphs(FontFace font, int maxCount)
        {
            ArgumentNullException.ThrowIfNull(font);
            ObjectDisposedException.ThrowIf(_disposed, this);
            BaseApp.ResizeSemaphore.Wait();
            try { return GlyphPrewarm.Run(owner._glyphAtlas, RasterSize, font, maxCount, _prewarmCursors); }
            finally { BaseApp.ResizeSemaphore.Release(); }
        }

        public void Prepare(Draw2D frame)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!frame.IsSealed || _prepared != null || Vulkan.Device.InRenderPass)
                throw new InvalidOperationException("Prepare requires a sealed frame outside render passes.");
            _prepared = frame;
            _submitted = false;
            BaseApp.ResizeSemaphore.Wait();
            try
            {
                _pipeline ??= new Draw2DPipeline();
                foreach (var command in frame.Commands)
                {
                    var destination = command.Destination;
                    var source = command.Source;
                    VkTexture texture;
                    float pixelRange = 0;
                    if (command.Kind == Draw2DKind.Glyph)
                    {
                        if (!owner._glyphAtlas.TryEnsureStableGlyph(command.Font!, RasterSize, command.CodePoint, out var entry, out texture))
                            throw new InvalidOperationException($"Cannot rasterize glyph U+{command.CodePoint:X}.");
                        var metrics = entry.GlyphMetrics;
                        if (!metrics.HasPlaneBounds) throw new InvalidOperationException("MSDF plane bounds are required.");
                        float scale = command.FontSize / (float)RasterSize * command.GlyphScale;
                        destination = new(destination.X + metrics.PlaneLeft * scale, destination.Y - metrics.PlaneTop * scale,
                            (metrics.PlaneRight - metrics.PlaneLeft) * scale, (metrics.PlaneTop - metrics.PlaneBottom) * scale);
                        source = new(entry.SourceX, entry.SourceY, entry.SourceWidth, entry.SourceHeight);
                        pixelRange = entry.PixelRange;
                    }
                    else if (command.Kind == Draw2DKind.Image)
                    {
                        if (command.Image is not ImageLease lease || lease.Owner != this || lease.Released)
                            throw new InvalidOperationException("Image belongs to a different or closed graphics device.");
                        texture = lease.Texture;
                    }
                    else
                    {
                        texture = Vulkan.Device.White;
                        source = new(0, 0, 1, 1);
                    }
                    if (!destination.IsEmpty)
                        _quads.Add((texture, BuildConstants(command, destination, source, texture, frame.OutputSize, pixelRange)));
                }
                owner._glyphAtlas.FlushStablePages();
                foreach (var quad in _quads)
                {
                    // Upload dependencies and layout transitions belong outside Overlay.
                    quad.Texture.EnsureReadyForRendering(Vulkan.Device.GraphicsCommandBuffer);
                    _sets.Add(_pipeline.Prepare(quad.Texture));
                }
            }
            finally { BaseApp.ResizeSemaphore.Release(); }
        }

        static Draw2DConstants BuildConstants(Draw2DCommand command, Rect2D destination, Rect2D source,
            VkTexture texture, Vector2 outputSize, float pixelRange)
        {
            var origin = Vector2.Transform(destination.Position, command.Transform);
            var axisX = Vector2.TransformNormal(new(destination.Width, 0), command.Transform);
            var axisY = Vector2.TransformNormal(new(0, destination.Height), command.Transform);
            // Season Vulkan passes use a negative-height viewport. No WinUI composition compensation.
            var toNdc = new Vector2(2 / outputSize.X, -2 / outputSize.Y);
            origin = origin * toNdc + new Vector2(-1, 1);
            axisX *= toNdc;
            axisY *= toNdc;
            float invW = 1f / texture.Width, invH = 1f / texture.Height;
            var uv = new Vector4(source.X * invW, source.Y * invH, source.Width * invW, source.Height * invH);
            if ((command.Flip & ImageFlip2D.Horizontal) != 0) { uv.X += uv.Z; uv.Z = -uv.Z; }
            if ((command.Flip & ImageFlip2D.Vertical) != 0) { uv.Y += uv.W; uv.W = -uv.W; }
            float insetX = Math.Min(0.5f, source.Width * 0.5f), insetY = Math.Min(0.5f, source.Height * 0.5f);
            return new()
            {
                OriginXAxis = new(origin, axisX.X, axisX.Y), YAxis = new(axisY, 0, 0),
                Uv = uv, Color = command.Color,
                Clip = new(command.Clip.X, command.Clip.Y, command.Clip.Right, command.Clip.Bottom),
                Parameters = new(command.Sampling == Sampling2D.Point ? 1 : 0, pixelRange, invW, invH),
                UvClamp = new((source.X + insetX) * invW, (source.Y + insetY) * invH,
                    (source.Right - insetX) * invW, (source.Bottom - insetY) * invH)
            };
        }

        public void Submit(Draw2D frame)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_prepared != frame || _submitted || !frame.IsSealed || !Vulkan.Device.InRenderPass ||
                Vulkan.Device.ActivePassId != RenderPassId.Overlay || _sets.Count != _quads.Count)
                throw new InvalidOperationException("Immediate 2D must submit its prepared frame exactly once in Overlay.");
            _submitted = true;
            for (int i = 0; i < _quads.Count; i++) _pipeline!.Draw(_sets[i], _quads[i].Constants);
        }

        public void CompleteFrame()
        {
            _quads.Clear();
            _sets.Clear();
            _pipeline?.CompleteFrame();
            _prepared = null;
            _submitted = false;
        }

        void Release(ImageLease lease)
        {
            lock (_lifetime)
            {
                if (lease.Released) return;
                lease.Released = true;
                _leases.Remove(lease);
                lock (owner.DictionaryVKTexture)
                {
                    if (lease.Texture.RefCount == 1 &&
                        owner.DictionaryVKTexture.TryGetValue(lease.Name, out var current) && current == lease.Texture)
                        owner.DictionaryVKTexture.Remove(lease.Name);
                    // Texture.Release enqueues native handles; descriptors retire independently after the same timeline.
                    lease.Texture.Release();
                }
            }
        }

        public void Dispose()
        {
            lock (_lifetime)
            {
                if (_disposed) return;
                _disposed = true;
                CompleteFrame();
                foreach (var lease in _leases.ToArray()) Release(lease);
                owner._glyphAtlas.DisposeStablePages(texture => texture.Dispose());
                if (_pipeline is { } pipeline)
                {
                    Vulkan.Device.EnqueueDeferredRelease(pipeline.Dispose);
                    _pipeline = null;
                }
            }
        }

        sealed class ImageLease(ImmediateBackend owner, string name, VkTexture texture) : Image2DResource
        {
            internal ImmediateBackend Owner => owner;
            internal string Name => name;
            internal VkTexture Texture => texture;
            internal bool Released;
            public override Vector2 PixelSize => new(texture.Width, texture.Height);
            public override void Dispose() => owner.Release(this);
        }
    }
}
