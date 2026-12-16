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
using System.Numerics;
using System.Runtime.InteropServices;

namespace Veldrid.SceneGraph
{
    public interface IGeometry : IDrawable
    {
        bool IndexOfVertex(Vector3 vertex, out uint index);
    }

    public interface IGeometry<T> : IGeometry where T : struct, IPrimitiveElement
    {
        T[] VertexData { get; set; }
        uint[] IndexData { get; set; }

        IVertexBuffer InstanceVertexBuffer { get; set; }
    }

    public class Geometry<T> : Drawable, IGeometry<T>, IDeviceResourceOwner where T : unmanaged, IPrimitiveElement
    {
        private readonly Dictionary<GraphicsDevice, DeviceBuffer> _indexBufferCache
            = new Dictionary<GraphicsDevice, DeviceBuffer>();

        private uint[] _indexData;

        // Per device: this geometry's own vertex buffer, then InstanceVertexBuffer's, which belongs to that object.
        private readonly Dictionary<GraphicsDevice, List<DeviceBuffer>> _vertexBufferCache
            = new Dictionary<GraphicsDevice, List<DeviceBuffer>>();

        private T[] _vertexData;

        protected Geometry()
        {
        }

        private int SizeOfVertexData => Marshal.SizeOf(default(T));

        public T[] VertexData
        {
            get => _vertexData;
            set
            {
                foreach (var (device, buffers) in _vertexBufferCache)
                    DeviceResourceTracker.For(device).Retire(buffers[0]);
                _vertexBufferCache.Clear();
                _vertexData = value;
            }
        }

        public IVertexBuffer InstanceVertexBuffer { get; set; }

        public uint[] IndexData
        {
            get => _indexData;
            set
            {
                foreach (var (device, buffer) in _indexBufferCache)
                    DeviceResourceTracker.For(device).Retire(buffer);
                _indexBufferCache.Clear();
                _indexData = value;
            }
        }

        void IDeviceResourceOwner.ReleaseDeviceResources(GraphicsDevice device, List<IDisposable> released)
        {
            if (_vertexBufferCache.Remove(device, out var buffers)) released.Add(buffers[0]);
            if (_indexBufferCache.Remove(device, out var indexBuffer)) released.Add(indexBuffer);
        }

        void IDeviceResourceOwner.MarkUsed(DeviceResourceTracker tracker)
        {
            tracker.Use(this);
            if (InstanceVertexBuffer is IDeviceResourceOwner instanceBuffer) tracker.Use(instanceBuffer);
        }

        // public T[] GetVertexArray()
        // {
        //     return VertexData;
        //     
        //     var result = new Vector3[VertexData.Length];
        //     for(var i=0; i<VertexData.Length; ++i)
        //     {
        //         result[i] = VertexData[i].VertexPosition;
        //     }
        //
        //     return result;
        // }

        public bool IndexOfVertex(Vector3 vertex, out uint index)
        {
            index = 0;
            foreach (var val in VertexData)
            {
                if (val.VertexPosition == vertex) return true;
                index++;
            }

            return false;
        }

        public override void ConfigureDeviceBuffers(GraphicsDevice device, ResourceFactory factory)
        {
            var hasVertexBuffers = _vertexBufferCache.TryGetValue(device, out var vertexBuffers);
            var hasIndexBuffer = _indexBufferCache.ContainsKey(device);
            if (hasVertexBuffers && hasIndexBuffer)
            {
                if (null != InstanceVertexBuffer || vertexBuffers.Count > 1)
                    UpdateInstanceBuffer(device, factory, vertexBuffers);
                return;
            }

            // The collector would keep these until the device is disposed; the tracker frees them once unused.
            var tracker = DeviceResourceTracker.For(device);
            var untrackedFactory = DeviceResourceTracker.Untracked(factory);

            if (!hasVertexBuffers)
            {
                vertexBuffers = new List<DeviceBuffer>();

                var vtxBufferDesc =
                    new BufferDescription((uint) (VertexData.Length * SizeOfVertexData), BufferUsage.VertexBuffer);
                var vbo = untrackedFactory.CreateBuffer(vtxBufferDesc);
                device.UpdateBuffer(vbo, 0, VertexData);

                vertexBuffers.Add(vbo);

                if (null != InstanceVertexBuffer)
                {
                    InstanceVertexBuffer.ConfigureDeviceBuffers(device, factory);
                    var ivbo = InstanceVertexBuffer.GetVertexBufferForDevice(device);
                    vertexBuffers.Add(ivbo);
                }

                _vertexBufferCache.Add(device, vertexBuffers);
            }

            if (!hasIndexBuffer)
            {
                var idxBufferDesc =
                    new BufferDescription((uint) (IndexData.Length * sizeof(uint)), BufferUsage.IndexBuffer);
                var ibo = untrackedFactory.CreateBuffer(idxBufferDesc);
                device.UpdateBuffer(ibo, 0, IndexData);

                _indexBufferCache.Add(device, ibo);
            }

            tracker.Track(this);
        }

        // InstanceVertexBuffer's device buffer is not this geometry's: it is recreated if that object's resources were
        // released, and changes with the property. Keep the cached list pointing at the current one.
        private void UpdateInstanceBuffer(GraphicsDevice device, ResourceFactory factory, List<DeviceBuffer> vertexBuffers)
        {
            if (null == InstanceVertexBuffer)
            {
                vertexBuffers.RemoveRange(1, vertexBuffers.Count - 1);
                return;
            }

            InstanceVertexBuffer.ConfigureDeviceBuffers(device, factory);
            var ivbo = InstanceVertexBuffer.GetVertexBufferForDevice(device);
            if (vertexBuffers.Count < 2) vertexBuffers.Add(ivbo);
            else vertexBuffers[1] = ivbo;
        }

        public override List<DeviceBuffer> GetVertexBufferForDevice(GraphicsDevice device)
        {
            if (_vertexBufferCache.ContainsKey(device))
                return _vertexBufferCache[device];
            throw new Exception("No vertex buffer for device");
        }

        public override DeviceBuffer GetIndexBufferForDevice(GraphicsDevice device)
        {
            if (_indexBufferCache.ContainsKey(device))
                return _indexBufferCache[device];
            throw new Exception("No index buffer for device");
        }

        public override void UpdateDeviceBuffers(GraphicsDevice device)
        {
            if (null != InstanceVertexBuffer) InstanceVertexBuffer.UpdateDeviceBuffers(device);
        }

        public override IPrimitiveFunctor CreateTemplatePrimitiveFunctor(IPrimitiveFunctorDelegate pfd)
        {
            return new TemplatePrimitiveFunctor<T>(pfd, this);
        }

        public override bool Supports(IPrimitiveFunctor functor)
        {
            return true;
        }

        public override void Accept(IPrimitiveFunctor functor)
        {
            base.Accept(functor);
            foreach (var pSet in PrimitiveSets) pSet.Accept(functor);
        }

        public override bool Supports(IPrimitiveIndexFunctor functor)
        {
            return true;
        }

        public override void Accept(IPrimitiveIndexFunctor functor)
        {
        }

        public static IGeometry<T> Create()
        {
            return new Geometry<T>();
        }


        protected override Type GetVertexType()
        {
            return typeof(T);
        }

        protected override void DrawImplementation(GraphicsDevice device, List<Tuple<uint, ResourceSet>> resourceSets,
            CommandList commandList)
        {
            foreach (var primitiveSet in PrimitiveSets) primitiveSet.Draw(commandList);
        }

        protected override IBoundingBox ComputeBoundingBox()
        {
            var bb = BoundingBox.Create();
            foreach (var pset in PrimitiveSets) bb.ExpandBy(pset.GetBoundingBox());

            return bb;
        }
    }
}