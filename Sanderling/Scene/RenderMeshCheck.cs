using System.Collections.Generic;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace Sanderling.Scene
{
    /// <summary>
    /// Finds visible objects that have no (or an incomplete) render mesh.
    ///
    /// Rhino's own mouse navigation draws in "dynamic display" mode, which skips creating missing render meshes
    /// while the view is moving. A plug-in can only request a full redraw (RhinoView.Redraw; RhinoCommon has no way
    /// to enter dynamic display), and every full redraw tries to mesh such objects again ("Creating meshes" in the
    /// status bar). If an object cannot be meshed, or its mesh is incomplete, that happens on every navigation frame.
    /// </summary>
    internal static class RenderMeshCheck
    {
        private const int MaxBlockDepth = 8;

        /// <summary>Visible surface-type objects (and block instances containing them) without a complete render mesh.</summary>
        public static List<RhinoObject> FindMissing(RhinoDoc doc)
        {
            List<RhinoObject> result = new List<RhinoObject>();
            if (doc == null) return result;

            ObjectEnumeratorSettings settings = new ObjectEnumeratorSettings();
            settings.NormalObjects = true;
            settings.LockedObjects = true;
            settings.HiddenObjects = false;
            settings.VisibleFilter = true;
            settings.ReferenceObjects = true;
            settings.IncludeLights = false;
            settings.IncludeGrips = false;
            settings.IncludePhantoms = false;
            settings.ObjectTypeFilter = ObjectType.Brep | ObjectType.Extrusion | ObjectType.Surface
                                      | ObjectType.SubD | ObjectType.InstanceReference;

            Dictionary<int, bool> definitions = new Dictionary<int, bool>(); // definition index -> has missing meshes
            foreach (RhinoObject obj in doc.Objects.GetObjectList(settings))
            {
                if (obj == null) continue;
                if (IsMissing(obj, definitions, 0)) result.Add(obj);
            }
            return result;
        }

        private static bool IsMissing(RhinoObject obj, Dictionary<int, bool> definitions, int depth)
        {
            InstanceObject instance = obj as InstanceObject;
            if (instance != null)
            {
                InstanceDefinition definition = instance.InstanceDefinition;
                if (definition == null || depth >= MaxBlockDepth) return false;

                bool missing;
                if (definitions.TryGetValue(definition.Index, out missing)) return missing;
                definitions[definition.Index] = false; // guards against recursive definitions

                missing = false;
                RhinoObject[] children = definition.GetObjects();
                if (children != null)
                {
                    foreach (RhinoObject child in children)
                    {
                        if (child != null && IsMissing(child, definitions, depth + 1))
                        {
                            missing = true;
                            break;
                        }
                    }
                }
                definitions[definition.Index] = missing;
                return missing;
            }

            if (!obj.IsMeshable(MeshType.Render)) return false;

            int expected = 1;
            Brep brep = obj.Geometry as Brep;
            if (brep != null) expected = brep.Faces.Count; // a b-rep has one render mesh per face
            if (expected <= 0) return false;

            int count;
            try
            {
                count = obj.MeshCount(MeshType.Render, null);
            }
            catch
            {
                return false;
            }
            return count < expected;
        }
    }
}
