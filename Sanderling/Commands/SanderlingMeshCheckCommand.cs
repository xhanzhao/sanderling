using System.Collections.Generic;
using Sanderling.Navigation;
using Sanderling.Scene;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;

namespace Sanderling.Commands
{
    /// <summary>
    /// SanderlingMeshCheck - selects visible objects that have no complete render mesh.
    /// During navigation Rhino tries to mesh such objects again on every frame ("Creating meshes" in the status bar),
    /// which slows navigation down. Fix, re-mesh, hide or delete the selected objects.
    /// </summary>
    [System.Runtime.InteropServices.Guid("5b8e2f0a-7c1d-4f36-9a2e-3d4b6c8e1f72")]
    public class SanderlingMeshCheckCommand : Command
    {
        public override string EnglishName
        {
            get { return "SanderlingMeshCheck"; }
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            if (NavigationSession.IsRunning || doc == null) return Result.Nothing;

            List<RhinoObject> missing = RenderMeshCheck.FindMissing(doc);
            if (missing.Count == 0)
            {
                RhinoApp.WriteLine("Sanderling: All visible objects have render meshes.");
                return Result.Success;
            }

            doc.Objects.UnselectAll();
            int selected = 0;
            foreach (RhinoObject obj in missing)
            {
                if (obj.IsSelectable(true, false, false, true) && obj.Select(true) > 0) selected++;
            }
            doc.Views.Redraw();

            RhinoApp.WriteLine("Sanderling: {0} visible objects have no complete render mesh ({1} selected). " +
                               "Rhino tries to mesh them again on every navigation frame, which slows navigation down. " +
                               "Check them with Check / SelBadObjects, then fix, re-mesh, hide or delete them.",
                               missing.Count, selected);
            return Result.Success;
        }
    }
}
