using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Veldrid.SceneGraph.Tests
{
    [TestFixture]
    public class DeviceResourceTrackerShould
    {
        private static readonly TimeSpan FrameStep = TimeSpan.FromMilliseconds(50);

        private TimeSpan _now;
        private DeviceResourceTracker _tracker;

        [SetUp]
        public void SetUp()
        {
            _now = TimeSpan.FromSeconds(100);

            // The owners here never look at the device.
            _tracker = new DeviceResourceTracker(null, () => _now);
            _tracker.EndFrame();
        }

        [Test]
        public void ReleaseAnOwnerNoFrameHasUsedForOwnerTimeout()
        {
            var owner = new FakeOwner();
            var resource = owner.Resource;
            _tracker.Track(owner);

            RunFrames(DeviceResourceTracker.OwnerTimeout - FrameStep);
            Assert.That(owner.Releases, Is.EqualTo(0));
            Assert.That(resource.Disposals, Is.EqualTo(0));

            RunFrames(FrameStep);
            Assert.That(owner.Releases, Is.EqualTo(1));
            Assert.That(resource.Disposals, Is.EqualTo(1));
            Assert.That(_tracker.OwnerCount, Is.EqualTo(0));

            RunFrames(TimeSpan.FromSeconds(2));
            Assert.That(owner.Releases, Is.EqualTo(1), "released once only");
        }

        [Test]
        public void KeepAnOwnerEveryFrameUses()
        {
            var owner = new FakeOwner();
            _tracker.Track(owner);

            RunFrames(TimeSpan.FromSeconds(5), () => _tracker.Use(owner));

            Assert.That(owner.Releases, Is.EqualTo(0));
            Assert.That(_tracker.OwnerCount, Is.EqualTo(1));
        }

        [Test]
        public void NotCountAPauseBetweenFramesAsUnusedTime()
        {
            var owner = new FakeOwner();
            _tracker.Track(owner);

            // A view that stops rendering (hidden, minimized) for a minute.
            _now += TimeSpan.FromMinutes(1);
            _tracker.EndFrame();

            Assert.That(_tracker.Clock, Is.EqualTo(DeviceResourceTracker.MaxFrameStep));
            Assert.That(owner.Releases, Is.EqualTo(0));
        }

        [Test]
        public void NotMoveTheClockBackWhenTheTimeSourceDoes()
        {
            RunFrames(TimeSpan.FromSeconds(1));
            var clock = _tracker.Clock;

            _now -= TimeSpan.FromSeconds(10);
            _tracker.EndFrame();

            Assert.That(_tracker.Clock, Is.EqualTo(clock));
        }

        [Test]
        public void IgnoreUseOfAnOwnerItDoesNotTrack()
        {
            var owner = new FakeOwner();

            RunFrames(TimeSpan.FromSeconds(2), () => _tracker.Use(owner));

            Assert.That(owner.Releases, Is.EqualTo(0));
            Assert.That(_tracker.OwnerCount, Is.EqualTo(0));
        }

        [Test]
        public void TrackAnOwnerAgainAfterReleasingIt()
        {
            var owner = new FakeOwner();
            _tracker.Track(owner);
            RunFrames(DeviceResourceTracker.OwnerTimeout);
            Assert.That(owner.Releases, Is.EqualTo(1));

            // Drawn again: it recreates its resources and registers them.
            owner.Resource = new FakeResource();
            _tracker.Track(owner);
            RunFrames(DeviceResourceTracker.OwnerTimeout - FrameStep);
            Assert.That(owner.Releases, Is.EqualTo(1));

            RunFrames(FrameStep);
            Assert.That(owner.Releases, Is.EqualTo(2));
            Assert.That(owner.Resource, Is.Null);
        }

        [Test]
        public void DisposeARetiredResourceAtTheEndOfTheFrame()
        {
            var resource = new FakeResource();

            _tracker.Retire(resource);
            Assert.That(resource.Disposals, Is.EqualTo(0));

            _tracker.EndFrame();
            Assert.That(resource.Disposals, Is.EqualTo(1));

            _tracker.EndFrame();
            Assert.That(resource.Disposals, Is.EqualTo(1));
        }

        [Test]
        public void TimeOutStatesBeforeTheBuffersTheyBind()
        {
            // A render-group state's resource set binds its uniforms' buffers; the state must go first.
            Assert.That(DeviceResourceTracker.StateTimeout + DeviceResourceTracker.MaxFrameStep,
                Is.LessThan(DeviceResourceTracker.OwnerTimeout));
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

        private sealed class FakeResource : IDisposable
        {
            public int Disposals { get; private set; }

            public void Dispose() => Disposals++;
        }

        private sealed class FakeOwner : IDeviceResourceOwner
        {
            public FakeResource Resource { get; set; } = new FakeResource();
            public int Releases { get; private set; }

            public void ReleaseDeviceResources(GraphicsDevice device, List<IDisposable> released)
            {
                Releases++;
                if (Resource == null) return;
                released.Add(Resource);
                Resource = null;
            }
        }
    }
}
