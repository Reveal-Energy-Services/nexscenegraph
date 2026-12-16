using System;
using System.Collections.Generic;
using System.Numerics;
using NUnit.Framework;
using Veldrid.SceneGraph.RenderGraph;
using Veldrid.SceneGraph.Shaders.Standard;
using Veldrid.SceneGraph.VertexTypes;
using Veldrid.Utilities;

namespace Veldrid.SceneGraph.Tests
{
    /// <summary>
    /// GPU resources of drawables and render-group states, on a real (headless) D3D11 device: freed once frames stop
    /// using them, kept while they do.
    /// </summary>
    [TestFixture]
    public class SceneDeviceResourcesShould
    {
        private static readonly TimeSpan FrameStep = TimeSpan.FromMilliseconds(50);

        private GraphicsDevice _device;
        private DisposeCollectorResourceFactory _factory;
        private ResourceLayout _vpLayout;
        private Framebuffer _framebuffer;

        private TimeSpan _now;
        private DeviceResourceTracker _tracker;

        [OneTimeSetUp]
        public void CreateDevice()
        {
            if (!OperatingSystem.IsWindows()) Assert.Ignore("Needs Direct3D 11.");

            try
            {
                _device = GraphicsDevice.CreateD3D11(new GraphicsDeviceOptions(false));
            }
            catch (Exception e)
            {
                Assert.Ignore($"No Direct3D 11 device: {e.Message}");
            }

            // As the renderers create it: everything made through it is kept until the device is disposed.
            _factory = new DisposeCollectorResourceFactory(_device.ResourceFactory);

            _vpLayout = _factory.CreateResourceLayout(new ResourceLayoutDescription(
                new ResourceLayoutElementDescription("Projection", ResourceKind.UniformBuffer, ShaderStages.Vertex),
                new ResourceLayoutElementDescription("View", ResourceKind.UniformBuffer, ShaderStages.Vertex)));

            var color = _factory.CreateTexture(TextureDescription.Texture2D(
                16, 16, 1, 1, PixelFormat.B8_G8_R8_A8_UNorm, TextureUsage.RenderTarget));
            var depth = _factory.CreateTexture(TextureDescription.Texture2D(
                16, 16, 1, 1, PixelFormat.D24_UNorm_S8_UInt, TextureUsage.DepthStencil));
            _framebuffer = _factory.CreateFramebuffer(new FramebufferDescription(depth, color));
        }

        [OneTimeTearDown]
        public void DisposeDevice()
        {
            if (_device == null) return;

            RenderGroupState.ReleaseDevice(_device);
            _factory.DisposeCollector.DisposeAll();
            _device.Dispose();
        }

        [SetUp]
        public void SetUp()
        {
            _now = TimeSpan.FromSeconds(100);
            _tracker = DeviceResourceTracker.Attach(_device, () => _now);
            _tracker.EndFrame();
        }

        [TearDown]
        public void TearDown()
        {
            DeviceResourceTracker.ReleaseDevice(_device);
        }

        [Test]
        public void DisposeTheBuffersOfAGeometryNoFrameReaches()
        {
            var geometry = CreateGeometry();
            geometry.ConfigureDeviceBuffers(_device, _factory);
            var vertexBuffer = geometry.GetVertexBufferForDevice(_device)[0];
            var indexBuffer = geometry.GetIndexBufferForDevice(_device);

            RunFrames(DeviceResourceTracker.OwnerTimeout);

            Assert.That(vertexBuffer.IsDisposed, Is.True);
            Assert.That(indexBuffer.IsDisposed, Is.True);

            // Back in the scene: it draws with new ones.
            geometry.ConfigureDeviceBuffers(_device, _factory);
            Assert.That(geometry.GetVertexBufferForDevice(_device)[0].IsDisposed, Is.False);
            Assert.That(geometry.GetIndexBufferForDevice(_device).IsDisposed, Is.False);
        }

        [Test]
        public void KeepTheBuffersOfAGeometryFramesReach()
        {
            var geometry = CreateGeometry();
            geometry.ConfigureDeviceBuffers(_device, _factory);
            var vertexBuffer = geometry.GetVertexBufferForDevice(_device)[0];

            // What the cull visitor does for every drawable it reaches, inside the view frustum or not.
            RunFrames(TimeSpan.FromSeconds(5), () => ((IDeviceResourceOwner) geometry).MarkUsed(_tracker));

            Assert.That(vertexBuffer.IsDisposed, Is.False);
            Assert.That(geometry.GetVertexBufferForDevice(_device)[0], Is.SameAs(vertexBuffer));
        }

        [Test]
        public void DisposeAReplacedVertexBufferOnceTheFrameHasRun()
        {
            var geometry = CreateGeometry();
            geometry.ConfigureDeviceBuffers(_device, _factory);
            var vertexBuffer = geometry.GetVertexBufferForDevice(_device)[0];

            geometry.VertexData = Vertices(0.5f);
            Assert.That(vertexBuffer.IsDisposed, Is.False, "may still be bound in this frame's commands");

            _tracker.EndFrame();
            Assert.That(vertexBuffer.IsDisposed, Is.True);

            geometry.ConfigureDeviceBuffers(_device, _factory);
            Assert.That(geometry.GetVertexBufferForDevice(_device)[0], Is.Not.SameAs(vertexBuffer));
        }

        [Test]
        public void ReleaseARenderGroupStateNoFrameDraws()
        {
            var geometry = CreateGeometry();
            var group = RenderGroup.Create();
            var (state, renderInfo) = Draw(group, geometry);

            RunFrames(DeviceResourceTracker.StateTimeout + FrameStep, group.Reset);

            Assert.That(group.GetStateList(), Is.Empty);
            Assert.That(renderInfo.Pipeline.IsDisposed, Is.True);
            Assert.That(renderInfo.ResourceSet.IsDisposed, Is.True);
            Assert.That(renderInfo.ModelViewBuffer.IsDisposed, Is.True);

            // The drawable is back: a new state.
            var (newState, newRenderInfo) = Draw(group, geometry);
            Assert.That(newState, Is.Not.SameAs(state));
            Assert.That(newRenderInfo.Pipeline.IsDisposed, Is.False);
        }

        [Test]
        public void KeepARenderGroupStateEveryFrameDraws()
        {
            var geometry = CreateGeometry();
            var group = RenderGroup.Create();
            var (state, renderInfo) = Draw(group, geometry);

            RunFrames(TimeSpan.FromSeconds(5), () =>
            {
                group.Reset();
                var (drawnState, drawnRenderInfo) = Draw(group, geometry);
                Assert.That(drawnState, Is.SameAs(state));
                Assert.That(drawnRenderInfo, Is.SameAs(renderInfo));
            });

            Assert.That(renderInfo.Pipeline.IsDisposed, Is.False);
        }

        [Test]
        public void DisposeTheResourcesOfAStateWhoseDrawableCountChanged()
        {
            var geometry = CreateGeometry();
            var group = RenderGroup.Create();
            var (state, renderInfo) = Draw(group, geometry);

            group.Reset();
            var (sameState, newRenderInfo) = Draw(group, geometry, drawables: 2);

            Assert.That(sameState, Is.SameAs(state));
            Assert.That(newRenderInfo, Is.Not.SameAs(renderInfo));
            Assert.That(renderInfo.Pipeline.IsDisposed, Is.False, "may still be bound in this frame's commands");

            _tracker.EndFrame();
            Assert.That(renderInfo.Pipeline.IsDisposed, Is.True);
            Assert.That(renderInfo.ResourceSet.IsDisposed, Is.True);
            Assert.That(renderInfo.ModelViewBuffer.IsDisposed, Is.True);
            Assert.That(newRenderInfo.Pipeline.IsDisposed, Is.False);
        }

        [Test]
        public void DisposeEverythingWhenTheDeviceIsReleased()
        {
            var geometry = CreateGeometry();
            var group = RenderGroup.Create();
            var (_, renderInfo) = Draw(group, geometry);
            var vertexBuffer = geometry.GetVertexBufferForDevice(_device)[0];

            DeviceResourceTracker.ReleaseDevice(_device);

            Assert.That(vertexBuffer.IsDisposed, Is.True);
            Assert.That(renderInfo.Pipeline.IsDisposed, Is.True);
        }

        // What the renderer does for one state in a frame: the cull visitor adds the elements, the draw asks for the
        // pipeline and resources.
        private (IRenderGroupState, RenderGraph.RenderInfo) Draw(IRenderGroup group, IGeometry<Position3Color3> geometry,
            int drawables = 1)
        {
            ((IDeviceResourceOwner) geometry).MarkUsed(_tracker);
            geometry.ConfigureDeviceBuffers(_device, _factory);

            var state = group.GetOrCreateState(_device, geometry.PipelineState, PrimitiveTopology.LineStrip, geometry);
            for (var i = 0; i < drawables; ++i)
                state.Elements.Add(new RenderGroupElement
                {
                    ModelViewMatrix = Matrix4x4.Identity,
                    VertexBuffers = geometry.GetVertexBufferForDevice(_device),
                    IndexBuffer = geometry.GetIndexBufferForDevice(_device),
                    PrimitiveSets = new List<IPrimitiveSet>(geometry.PrimitiveSets)
                });

            return (state, state.GetPipelineAndResources(_device, _factory, _vpLayout, _framebuffer));
        }

        private void RunFrames(TimeSpan duration, Action eachFrame = null)
        {
            var end = _tracker.Clock + duration;
            while (_tracker.Clock < end)
            {
                eachFrame?.Invoke();
                _now += FrameStep;
                _tracker.EndFrame();
            }
        }

        private static IGeometry<Position3Color3> CreateGeometry()
        {
            var geometry = Geometry<Position3Color3>.Create();
            geometry.VertexData = Vertices(1);
            geometry.IndexData = new[] {0u, 1u, 2u};
            geometry.VertexLayouts = new List<VertexLayoutDescription> {Position3Color3.VertexLayoutDescription};
            geometry.PrimitiveSets.Add(DrawElements<Position3Color3>.Create(
                geometry, PrimitiveTopology.LineStrip, 3, 1, 0, 0, 0));
            geometry.PipelineState.ShaderSet = Position3Color3Shader.Instance.ShaderSet;
            return geometry;
        }

        private static Position3Color3[] Vertices(float size) => new[]
        {
            new Position3Color3(new Vector3(-size, -size, 0), Vector3.UnitX),
            new Position3Color3(new Vector3(size, -size, 0), Vector3.UnitY),
            new Position3Color3(new Vector3(0, size, 0), Vector3.UnitZ)
        };
    }
}
