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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Veldrid.Utilities;

namespace Veldrid.SceneGraph
{
    /// <summary>
    /// An object that creates GPU resources on a device for the scene to draw with, and can give them up.
    /// </summary>
    internal interface IDeviceResourceOwner
    {
        /// <summary>
        /// Forgets the resources this object created on <paramref name="device"/> and adds them to
        /// <paramref name="released"/> for the caller to dispose. Using the object again creates new ones.
        /// </summary>
        void ReleaseDeviceResources(GraphicsDevice device, List<IDisposable> released);

        /// <summary>
        /// Marks this object, and what it draws with but does not own, as used by the current frame.
        /// </summary>
        void MarkUsed(DeviceResourceTracker tracker) => tracker.Use(this);
    }

    /// <summary>
    /// Owns the GPU resources that scene objects (geometry, vertex buffers, uniforms, render-group states) create on
    /// one device, and disposes them once the frames stop using the object that created them.
    /// </summary>
    /// <remarks>
    /// These resources used to go through the renderer's <see cref="DisposeCollectorResourceFactory"/>, which kept
    /// every one of them until the device was disposed. A scene that replaces its drawables (an application
    /// rebuilding geometry as a timeline plays) therefore grew GPU memory without bound. Owners now create them through
    /// the factory that collector wraps (<see cref="Untracked"/>) and register here.
    /// <para>
    /// An owner no frame has used for <see cref="OwnerTimeout"/> is released: it was removed from the scene or switched
    /// off. If it is drawn again, it creates its resources anew. Culling keeps an owner in use: the cull visitor marks
    /// every drawable it reaches, inside the view frustum or not. Time only counts while frames are rendered, and one
    /// frame counts at most <see cref="MaxFrameStep"/>, so a view that stops rendering (hidden, minimized) keeps all of
    /// its resources.
    /// </para>
    /// <para>
    /// Everything but <see cref="Retire"/> runs on the thread that renders with the device.
    /// </para>
    /// </remarks>
    internal sealed class DeviceResourceTracker
    {
        /// <summary>
        /// How long a render-group state may go undrawn before its pipeline and resource set are released.
        /// </summary>
        internal static readonly TimeSpan StateTimeout = TimeSpan.FromSeconds(0.5);

        /// <summary>
        /// How long an owner may go unused before its resources are released. Longer than
        /// <see cref="StateTimeout"/> plus one frame, so a render-group state whose resource set binds an owner's
        /// buffer is always released before that buffer.
        /// </summary>
        internal static readonly TimeSpan OwnerTimeout = TimeSpan.FromSeconds(1);

        /// <summary>
        /// The most one frame advances <see cref="Clock"/>: a pause between frames is not time the scene went unused.
        /// </summary>
        internal static readonly TimeSpan MaxFrameStep = TimeSpan.FromMilliseconds(100);

        private static readonly ConditionalWeakTable<GraphicsDevice, DeviceResourceTracker> s_trackers = new();
        private static readonly long s_start = Stopwatch.GetTimestamp();

        private readonly GraphicsDevice _device;
        private readonly Func<TimeSpan> _timeSource;
        private readonly Dictionary<IDeviceResourceOwner, TimeSpan> _lastUse = new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentQueue<IDisposable> _retired = new();
        private TimeSpan? _lastFrameTime;

        internal DeviceResourceTracker(GraphicsDevice device, Func<TimeSpan> timeSource)
        {
            _device = device;
            _timeSource = timeSource;
        }

        /// <summary>
        /// Rendering time on this device: advanced by every <see cref="EndFrame"/>, by at most <see cref="MaxFrameStep"/>.
        /// </summary>
        public TimeSpan Clock { get; private set; }

        /// <summary>
        /// The number of owners holding resources on this device.
        /// </summary>
        internal int OwnerCount => _lastUse.Count;

        public static DeviceResourceTracker For(GraphicsDevice device) =>
            s_trackers.GetValue(device, d => new DeviceResourceTracker(d, () => Stopwatch.GetElapsedTime(s_start)));

        /// <summary>
        /// For tests: gives <paramref name="device"/> a new tracker that reads the time from
        /// <paramref name="timeSource"/>. Resources the previous tracker held are not released.
        /// </summary>
        internal static DeviceResourceTracker Attach(GraphicsDevice device, Func<TimeSpan> timeSource)
        {
            var tracker = new DeviceResourceTracker(device, timeSource);
            s_trackers.AddOrUpdate(device, tracker);
            return tracker;
        }

        /// <summary>
        /// The factory to create tracked resources with: the one a <see cref="DisposeCollectorResourceFactory"/> wraps,
        /// so that the collector does not keep them until the device is disposed.
        /// </summary>
        public static ResourceFactory Untracked(ResourceFactory factory) =>
            factory is DisposeCollectorResourceFactory collector ? collector.Factory : factory;

        /// <summary>
        /// Disposes every resource tracked on <paramref name="device"/>. Call before disposing the device.
        /// </summary>
        public static void ReleaseDevice(GraphicsDevice device)
        {
            if (!s_trackers.TryGetValue(device, out var tracker)) return;
            s_trackers.Remove(device);
            tracker.ReleaseAll();
        }

        /// <summary>
        /// Records that <paramref name="owner"/> holds resources on this device, and that the current frame uses it.
        /// </summary>
        public void Track(IDeviceResourceOwner owner) => _lastUse[owner] = Clock;

        /// <summary>
        /// Records that the current frame uses <paramref name="owner"/>. Does nothing for one that holds no
        /// resources on this device.
        /// </summary>
        public void Use(IDeviceResourceOwner owner)
        {
            ref var lastUse = ref CollectionsMarshal.GetValueRefOrNullRef(_lastUse, owner);
            if (!Unsafe.IsNullRef(ref lastUse)) lastUse = Clock;
        }

        /// <summary>
        /// Stops tracking <paramref name="owner"/> on <paramref name="device"/>: it released its resources there itself.
        /// </summary>
        public static void Forget(GraphicsDevice device, IDeviceResourceOwner owner)
        {
            if (s_trackers.TryGetValue(device, out var tracker)) tracker._lastUse.Remove(owner);
        }

        /// <summary>
        /// Takes a resource its owner replaced; it is disposed at the end of the next frame, once the commands that
        /// may still use it have run. Safe to call from any thread.
        /// </summary>
        public void Retire(IDisposable resource)
        {
            if (resource != null) _retired.Enqueue(resource);
        }

        /// <summary>
        /// Call once a frame's commands have completed: advances <see cref="Clock"/>, releases the owners that have
        /// gone unused for <see cref="OwnerTimeout"/> and disposes retired resources.
        /// </summary>
        public void EndFrame()
        {
            var now = _timeSource();
            if (_lastFrameTime is { } last)
            {
                var step = now - last;
                Clock += step < TimeSpan.Zero ? TimeSpan.Zero : step > MaxFrameStep ? MaxFrameStep : step;
            }
            _lastFrameTime = now;

            List<IDeviceResourceOwner> stale = null;
            foreach (var (owner, lastUse) in _lastUse)
                if (Clock - lastUse >= OwnerTimeout)
                    (stale ??= new List<IDeviceResourceOwner>()).Add(owner);

            if (stale != null)
            {
                var released = new List<IDisposable>();
                foreach (var owner in stale)
                {
                    _lastUse.Remove(owner);
                    owner.ReleaseDeviceResources(_device, released);
                }
                foreach (var resource in released) resource.Dispose();
            }

            DisposeRetired();
        }

        private void ReleaseAll()
        {
            var released = new List<IDisposable>();
            foreach (var owner in _lastUse.Keys) owner.ReleaseDeviceResources(_device, released);
            _lastUse.Clear();
            foreach (var resource in released) resource.Dispose();
            DisposeRetired();
        }

        private void DisposeRetired()
        {
            while (_retired.TryDequeue(out var resource)) resource.Dispose();
        }
    }
}
