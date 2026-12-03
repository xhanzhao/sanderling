using System;
using System.Collections.Generic;
using Sanderling.Navigation;
using Rhino;
using Rhino.DocObjects;
using Rhino.Display;
using Rhino.Geometry;

namespace Sanderling.Display
{
    /// <summary>
    /// Draw distance: while navigating, objects whose bounding box is farther from the camera than the
    /// draw distance are not drawn.
    ///
    /// Rhino only culls objects outside the view frustum; it has no occlusion culling. Standing in a small room of a
    /// large model, every context building in the viewing direction is still drawn although walls hide it, so the
    /// frame rate stays low. Skipping distant objects removes that cost.
    ///
    /// Bounding boxes are collected once when the session starts (objects added later are always drawn). The culling
    /// callback only does a dictionary lookup and a box distance test per object. It is only enabled during
    /// navigation, and only the navigation view is redrawn while it is enabled.
    /// </summary>
    internal sealed class DistanceCuller : DisplayConduit
    {
        private readonly NavigationState _state;
        private readonly double _distanceSquared;
        private readonly Dictionary<uint, BoundingBox> _boxes = new Dictionary<uint, BoundingBox>();

        /// <param name="distance">Draw distance in model units</param>
        public DistanceCuller(RhinoDoc doc, NavigationState state, double distance)
        {
            _state = state;
            _distanceSquared = distance * distance;

            ObjectEnumeratorSettings settings = new ObjectEnumeratorSettings();
            settings.NormalObjects = true;
            settings.LockedObjects = true;
            settings.HiddenObjects = false;
            settings.VisibleFilter = true;
            settings.ReferenceObjects = true;
            settings.IncludeLights = false;
            settings.IncludeGrips = false;
            settings.IncludePhantoms = false;

            foreach (RhinoObject obj in doc.Objects.GetObjectList(settings))
            {
                if (obj == null) continue;
                try
                {
                    GeometryBase geometry = obj.Geometry;
                    if (geometry == null) continue;
                    BoundingBox box = geometry.GetBoundingBox(true);
                    if (box.IsValid) _boxes[obj.RuntimeSerialNumber] = box;
                }
                catch (Exception)
                {
                    // An object without a usable bounding box is simply always drawn
                }
            }
        }

        public int ObjectCount { get { return _boxes.Count; } }

        protected override void ObjectCulling(CullObjectEventArgs e)
        {
            BoundingBox box;
            if (!_boxes.TryGetValue(e.RhinoObjectSerialNumber, out box)) return;

            Point3d p = _state.Position;
            double dx = Gap(p.X, box.Min.X, box.Max.X);
            double dy = Gap(p.Y, box.Min.Y, box.Max.Y);
            double dz = Gap(p.Z, box.Min.Z, box.Max.Z);
            if (dx * dx + dy * dy + dz * dz > _distanceSquared) e.CullObject = true;
        }

        /// <summary>Distance from v to the interval [min, max] (0 inside).</summary>
        private static double Gap(double v, double min, double max)
        {
            if (v < min) return min - v;
            if (v > max) return v - max;
            return 0.0;
        }
    }
}
