//
// Copyright 2018-2021 Sean Spicer 
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
// 
//    http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
//

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Veldrid.SceneGraph.RenderGraph
{
    public struct RenderGroupElement
    {
        public List<IPrimitiveSet> PrimitiveSets;
        public Matrix4x4 ModelViewMatrix;
        public List<DeviceBuffer> VertexBuffers;
        public DeviceBuffer IndexBuffer;
    }

    public interface IRenderGroup
    {
        bool HasDrawableElements();
        void Reset();
        IEnumerable<IRenderGroupState> GetStateList();

        IRenderGroupState GetOrCreateState(GraphicsDevice device, IPipelineState pso, PrimitiveTopology pt,
            IDrawable drawable);
    }

    public class RenderGroup : IRenderGroup
    {
        private readonly Dictionary<Tuple<IPipelineState, PrimitiveTopology, string>, List<IRenderGroupState>>
            RenderGroupStateCache;

        private GraphicsDevice _device;

        protected RenderGroup()
        {
            RenderGroupStateCache =
                new Dictionary<Tuple<IPipelineState, PrimitiveTopology, string>, List<IRenderGroupState>>();
        }

        public bool HasDrawableElements()
        {
            return RenderGroupStateCache.Count > 0;
        }

        public void Reset()
        {
            // A state no frame has drawn for DeviceResourceTracker.StateTimeout lost its drawables: they left the
            // scene, were switched off or now use another pipeline state. Release it, with its pipeline and resource
            // set; otherwise the cache, and the GPU memory it holds, grows with every drawable the scene ever had.
            // Clearing the whole cache instead would recreate every pipeline each frame.
            var clock = _device != null ? DeviceResourceTracker.For(_device).Clock : (TimeSpan?) null;

            List<Tuple<IPipelineState, PrimitiveTopology, string>> emptyKeys = null;
            foreach (var (key, renderGroupStateList) in RenderGroupStateCache)
            {
                foreach (var rgs in renderGroupStateList) rgs.Elements.Clear();

                if (clock is not { } now) continue;

                renderGroupStateList.RemoveAll(state =>
                {
                    if (state is not RenderGroupState rgs || now - rgs.LastDrawn < DeviceResourceTracker.StateTimeout)
                        return false;

                    rgs.ReleaseUnmanagedResources();
                    return true;
                });

                if (renderGroupStateList.Count == 0)
                    (emptyKeys ??= new List<Tuple<IPipelineState, PrimitiveTopology, string>>()).Add(key);
            }

            if (emptyKeys != null)
                foreach (var key in emptyKeys)
                    RenderGroupStateCache.Remove(key);
        }

        public IEnumerable<IRenderGroupState> GetStateList()
        {
            foreach (var renderGroupStateList in RenderGroupStateCache.Values)
            foreach (var renderGroupState in renderGroupStateList)
                yield return renderGroupState;
        }

        public IRenderGroupState GetOrCreateState(GraphicsDevice device, IPipelineState pso, PrimitiveTopology pt,
            IDrawable drawable)
        {
            var modelOffset = 64u;
            if (device.UniformBufferMinOffsetAlignment > 64) modelOffset = device.UniformBufferMinOffsetAlignment;

            var maxAllowedDrawables = 65536u / modelOffset;

            _device = device;

            var key = new Tuple<IPipelineState, PrimitiveTopology, string>(pso, pt, drawable.VertexLayoutsDescription);
            if (RenderGroupStateCache.TryGetValue(key, out var renderGroupStateList))
            {
                // Check to see if this state list can accept any more drawables, if not, allocate a new one
                foreach (var renderGroupState in renderGroupStateList)
                    if (renderGroupState.Elements.Count < maxAllowedDrawables)
                        return renderGroupState;

                renderGroupStateList.Add(CreateState(device, pso, pt, drawable));
                return renderGroupStateList.Last();
            }

            renderGroupStateList = new List<IRenderGroupState> {CreateState(device, pso, pt, drawable)};
            RenderGroupStateCache.Add(key, renderGroupStateList);

            return renderGroupStateList.Last();
        }

        private static IRenderGroupState CreateState(GraphicsDevice device, IPipelineState pso, PrimitiveTopology pt,
            IDrawable drawable)
        {
            var state = RenderGroupState.Create(pso, pt, drawable.VertexLayouts);

            // A new state counts as drawn now, so that Reset keeps it until a frame has had the chance to draw it.
            if (state is RenderGroupState rgs) rgs.LastDrawn = DeviceResourceTracker.For(device).Clock;
            return state;
        }

        public static IRenderGroup Create()
        {
            return new RenderGroup();
        }
    }
}