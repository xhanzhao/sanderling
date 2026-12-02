using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using Sanderling.Display;
using Sanderling.Input;
using Sanderling.Settings;
using Rhino;
using Rhino.Commands;
using Rhino.Display;

namespace Sanderling.Navigation
{
    /// <summary>
    /// Full lifecycle of a navigation session:
    ///   prepare viewport -> install input -> real-time loop -> always restore Rhino state.
    ///
    /// The real-time loop runs inside the command (the command stays active until Esc):
    ///   while (!exit) { RhinoApp.Wait(); read input; update camera; redraw; }
    /// RhinoApp.Wait() pumps Windows messages so the Rhino UI stays responsive.
    /// </summary>
    internal sealed class NavigationSession
    {
        // Longest frame time that still counts fully as movement. Movement is speed * dt, so a lower cap makes the
        // camera slower than the configured speed whenever a frame takes longer than the cap (heavy models at
        // low FPS). 0.25 s keeps the real speed down to 4 FPS and still prevents a "teleport" after a long stall.
        private const double MaxDeltaTime = 0.25;
        private const double FlashDuration = 2.5;     // seconds a HUD message stays visible
        private const string SavedViewPrefix = "Sanderling View ";

        private static NavigationSession _current;

        public static bool IsRunning { get { return _current != null; } }

        private readonly RhinoDoc _doc;
        private readonly RhinoView _view;
        private readonly NavigationMode? _requestedMode; // null = use SanderlingSettings DefaultMode

        private FlyNavigationController _fly;
        private WalkNavigationController _walk;

        private InputController _input;
        private Guid _viewportId;
        private double _flashUntil;
        private bool _exitRequested;
        private bool _viewDestroyed;
        private string _exitReason;

        private NavigationSession(RhinoDoc doc, RhinoView view, NavigationMode? mode)
        {
            _doc = doc;
            _view = view;
            _requestedMode = mode;
        }

        /// <summary>Command entry point.</summary>
        /// <param name="doc">Active document</param>
        /// <param name="mode">Mode to start in, or null to use the DefaultMode from SanderlingSettings</param>
        public static Result Run(RhinoDoc doc, NavigationMode? mode)
        {
            if (_current != null)
            {
                RhinoApp.WriteLine("Sanderling: Navigation is already running.");
                return Result.Nothing;
            }
            if (doc == null) return Result.Failure;

            RhinoView view = doc.Views.ActiveView;
            if (view == null)
            {
                RhinoApp.WriteLine("Sanderling: No active view.");
                return Result.Failure;
            }
            if (view is RhinoPageView)
            {
                RhinoApp.WriteLine("Sanderling: Layout views are not supported yet. Switch to a model view and try again.");
                return Result.Failure;
            }
            NavigationSession session = new NavigationSession(doc, view, mode);
            _current = session;
            try
            {
                return session.Execute();
            }
            finally
            {
                _current = null;
            }
        }

        private Result Execute()
        {
            SanderlingPlugIn plugin = SanderlingPlugIn.Instance;
            PersistentSettings store = plugin != null ? plugin.Settings : null;
            NavigationSettings settings = NavigationSettings.Load(store);
            CollisionSettings collisionSettings = CollisionSettings.Load(store);

            RhinoViewport viewport = _view.ActiveViewport;
            double metersToModel = NavigationController.MetersToModelUnits(_doc);

            CameraController camera = new CameraController(viewport, metersToModel);
            camera.PrepareViewport();
            DisplayModeDescription originalDisplayMode = ApplyNavigationDisplayMode(viewport, settings);

            NavigationState state = new NavigationState();
            state.Mode = _requestedMode.HasValue ? _requestedMode.Value : settings.DefaultMode;
            state.LookMode = settings.LookMode;
            state.HudVisible = settings.ShowHud;
            state.CollisionEnabled = collisionSettings.CollisionEnabled;
            state.ShowStats = collisionSettings.ShowStats;
            state.FlySpeedIndex = SpeedLadder.Clamp(settings.SpeedIndex);
            state.WalkSpeedIndex = SpeedLadder.Clamp(settings.WalkSpeedIndex);
            state.UnitSystemName = _doc.ModelUnitSystem.ToString();
            camera.ReadCamera(state);
            state.LensLength = camera.LensLength;
            camera.Apply(state.Position, state.Yaw, state.Pitch); // Apply corrections such as the pitch clamp

            _fly = new FlyNavigationController(camera, state, settings, metersToModel);
            NavigationHUD hud = new NavigationHUD(state, settings, viewport.Id);
            DistanceCuller culler = CreateCuller(state, settings, metersToModel);
            InputController input = new InputController(_view.Handle);
            _input = input;
            // A long geometry build in Walk mode is cancelled by Esc, a click outside the viewport,
            // or the view / document closing
            _walk = new WalkNavigationController(camera, state, settings, collisionSettings, metersToModel, _doc,
                                                 () => _exitRequested || input.EscapePressed || input.OutsideClickPending);
            _viewportId = viewport.Id;

            Result result = Result.Success;
            SubscribeEvents();
            try
            {
                if (!input.Start())
                {
                    RhinoApp.WriteLine("Sanderling: Failed to install input hooks. Navigation cancelled.");
                    return Result.Failure;
                }

                hud.Enabled = true;
                if (culler != null) culler.Enabled = true;
                state.HudDirty = true;
                PrintHelp(settings, state.Mode);

                NavigationController controller = ControllerFor(state.Mode);
                if (PrepareRenderMeshes(state, input) && controller.OnActivated())
                {
                    RunLoop(input, controller, state, settings);
                }
            }
            catch (Exception ex)
            {
                RhinoApp.WriteLine("Sanderling: An error occurred and navigation was stopped. {0}", ex.Message);
                result = Result.Failure;
            }
            finally
            {
                // ---- Cleanup that must always run ----
                input.Dispose();          // Remove hooks, release and show the cursor
                input.ReplayOutsideClick();   // a click outside the viewport now does what it normally does
                hud.Enabled = false;
                if (culler != null) culler.Enabled = false;
                UnsubscribeEvents();

                // Only the speed levels (one per mode) are remembered between sessions.
                // Mode (F), look mode (Tab), HUD visibility (H) and collision (C) are session-only: every session starts
                // with the values configured in SanderlingSettings.
                settings.SpeedIndex = state.FlySpeedIndex;
                settings.WalkSpeedIndex = state.WalkSpeedIndex;
                settings.Save(store);

                if (!_viewDestroyed)
                {
                    if (originalDisplayMode != null)
                    {
                        try { viewport.DisplayMode = originalDisplayMode; } catch { }
                    }
                    try
                    {
                        // Another view may have been redrawn while distant objects were culled
                        if (culler != null) _doc.Views.Redraw();
                        else _view.Redraw();
                    }
                    catch { }
                }

                if (!string.IsNullOrEmpty(_exitReason))
                {
                    RhinoApp.WriteLine("Sanderling: {0}", _exitReason);
                }
                RhinoApp.WriteLine("Sanderling: Navigation ended. Run UndoView to return to the view before navigation.");
            }
            return result;
        }

        private void RunLoop(InputController input, NavigationController controller,
                             NavigationState state, NavigationSettings settings)
        {
            Stopwatch clock = Stopwatch.StartNew();
            double lastTime = clock.Elapsed.TotalSeconds;
            double fpsWindow = 0.0;
            int fpsFrames = 0;

            while (!_exitRequested)
            {
                // Pump Windows messages (hook callbacks, window repaints and Rhino events all happen here)
                RhinoApp.Wait();
                if (_exitRequested || _viewDestroyed) break;

                double frameStart = clock.Elapsed.TotalSeconds;
                double rawDt = frameStart - lastTime;
                lastTime = frameStart;
                if (rawDt < 0.0) rawDt = 0.0;
                double dt = rawDt > MaxDeltaTime ? MaxDeltaTime : rawDt;

                InputFrame frame = input.Update(state.LookMode);
                if (frame.ClickedOutside)
                {
                    RequestExit("Clicked outside the viewport.");
                    break;
                }
                if (frame.ExitRequested) break;

                if (frame.ToggleHud)
                {
                    state.HudVisible = !state.HudVisible;
                    state.HudDirty = true;
                    RhinoApp.WriteLine(state.HudVisible ? "Sanderling: HUD shown." : "Sanderling: HUD hidden - press H to show it again.");
                }

                if (frame.ToggleMode)
                {
                    state.Mode = state.Mode == NavigationMode.Fly ? NavigationMode.Walk : NavigationMode.Fly;
                    controller = ControllerFor(state.Mode);
                    if (!controller.OnActivated()) break; // geometry build cancelled with Esc: end navigation
                    state.HudDirty = true;
                    RhinoApp.WriteLine(state.Mode == NavigationMode.Walk
                        ? "Sanderling: Walk mode - WASD walks on the ground, Q/E disabled. Press F for Fly mode."
                        : "Sanderling: Fly mode. Press F for Walk mode.");

                    // Building the ground cache may take a while; do not count that time as movement
                    lastTime = clock.Elapsed.TotalSeconds;
                }

                if (frame.ToggleCollision)
                {
                    state.CollisionEnabled = !state.CollisionEnabled;
                    state.HudDirty = true;
                    string suffix = state.Mode == NavigationMode.Walk ? "." : " (applies in Walk mode).";
                    RhinoApp.WriteLine((state.CollisionEnabled ? "Sanderling: Collision on" : "Sanderling: Collision off") + suffix);
                }

                if (frame.SaveView)
                {
                    SaveNamedView(state, clock.Elapsed.TotalSeconds);
                }

                // Hide the HUD message once it has been visible long enough
                if (state.FlashMessage != null && clock.Elapsed.TotalSeconds > _flashUntil)
                {
                    state.FlashMessage = null;
                    state.HudDirty = true;
                }

                if (frame.ToggleLookMode)
                {
                    state.LookMode = state.LookMode == LookMode.Drag ? LookMode.Free : LookMode.Drag;
                    state.HudDirty = true;
                }

                bool cameraChanged = controller.Tick(frame, dt);
                bool redraw = cameraChanged || state.HudDirty;

                if (redraw)
                {
                    state.HudDirty = false;
                    _view.Redraw();
                    fpsFrames++;
                }

                fpsWindow += rawDt; // real time, so the HUD shows the true frame rate even below the dt cap
                if (fpsWindow >= 0.5)
                {
                    if (fpsFrames > 0) state.Fps = fpsFrames / fpsWindow;
                    fpsWindow = 0.0;
                    fpsFrames = 0;
                }

                if (redraw)
                {
                    Throttle(clock, frameStart, settings.MaxFps);
                }
                else
                {
                    Thread.Sleep(2); // Reduce CPU usage while idle
                }
            }
        }

        /// <summary>Frame rate cap, avoids spinning the GPU/CPU on light models.</summary>
        private static void Throttle(Stopwatch clock, double frameStart, int maxFps)
        {
            if (maxFps <= 0) return;
            double minFrame = 1.0 / maxFps;
            double spent = clock.Elapsed.TotalSeconds - frameStart;
            int sleepMs = (int)((minFrame - spent) * 1000.0);
            if (sleepMs > 0) Thread.Sleep(sleepMs);
        }

        /// <summary>
        /// Saves the current camera of the navigation viewport (position, direction, lens) as a named view,
        /// named "Sanderling View yyyy-MM-dd HH-mm-ss". Saving more than once in the same second appends (2), (3), ...
        /// Rhino does not accept ':' in named view names, so the time uses '-' as well.
        /// </summary>
        private void SaveNamedView(NavigationState state, double now)
        {
            string name = TryAddNamedView(SavedViewPrefix + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture));

            if (name != null)
            {
                RhinoApp.WriteLine("Sanderling: Saved named view \"{0}\".", name);
                state.FlashMessage = "VIEW SAVED  " + name;
            }
            else
            {
                RhinoApp.WriteLine("Sanderling: Failed to save the view.");
                state.FlashMessage = "VIEW NOT SAVED";
            }

            _flashUntil = now + FlashDuration;
            state.HudDirty = true;
        }

        /// <summary>
        /// Adds a named view from the navigation viewport, appending (2), (3), ... if the name already exists.
        /// Returns the name actually used, or null if Rhino did not add the view.
        /// </summary>
        private string TryAddNamedView(string baseName)
        {
            string name = baseName;
            int suffix = 2;
            while (_doc.NamedViews.FindByName(name) >= 0)
            {
                name = baseName + " (" + suffix.ToString(CultureInfo.InvariantCulture) + ")";
                suffix++;
            }

            try
            {
                int index = _doc.NamedViews.Add(name, _viewportId);
                // Double-check that the view really exists under this name
                if (index >= 0 && _doc.NamedViews.FindByName(name) >= 0) return name;
            }
            catch (Exception)
            {
                // Treated as not saved
            }
            return null;
        }

        /// <summary>Creates the draw distance culler (SanderlingSettings > Draw distance), or null when it is off.</summary>
        private DistanceCuller CreateCuller(NavigationState state, NavigationSettings settings, double metersToModel)
        {
            if (settings.DrawDistance <= 0.0) return null;
            try
            {
                DistanceCuller culler = new DistanceCuller(_doc, state, settings.DrawDistance * metersToModel);
                RhinoApp.WriteLine("Sanderling: Draw distance {0:0.#} m - objects farther from the camera are not drawn while navigating (SanderlingSettings, 0 = off).",
                                   settings.DrawDistance);
                return culler;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Switches the viewport to the display mode chosen for navigation (SanderlingSettings > Display mode).
        /// </summary>
        /// <returns>The viewport's original display mode to restore on exit, or null if nothing was changed.</returns>
        private static DisplayModeDescription ApplyNavigationDisplayMode(RhinoViewport viewport, NavigationSettings settings)
        {
            if (settings.NavigationDisplayMode == Guid.Empty) return null;
            try
            {
                DisplayModeDescription target = DisplayModeDescription.GetDisplayMode(settings.NavigationDisplayMode);
                DisplayModeDescription current = viewport.DisplayMode;
                if (target == null)
                {
                    RhinoApp.WriteLine("Sanderling: The navigation display mode no longer exists; keeping the current one. Choose another in SanderlingSettings.");
                    return null;
                }
                if (current == null || current.Id == target.Id) return null;

                viewport.DisplayMode = target;
                RhinoApp.WriteLine("Sanderling: Navigating in display mode \"{0}\"; \"{1}\" is restored on exit.",
                                   target.LocalName ?? target.EnglishName, current.LocalName ?? current.EnglishName);
                return current;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Rhino creates an object's render mesh the first time a full redraw sees it. Its own mouse navigation
        /// draws in dynamic display mode and postpones that, but a plug-in can only request full redraws, so every
        /// navigation frame that brings unmeshed objects into view stalled on "Creating meshes". All missing render
        /// meshes of visible objects are therefore created once, up front, with a progress meter (Esc cancels).
        /// Objects that still have no complete mesh afterwards cannot be meshed and would be retried every frame.
        /// </summary>
        /// <returns>false if the user cancelled; navigation then ends.</returns>
        private bool PrepareRenderMeshes(NavigationState state, InputController input)
        {
            System.Collections.Generic.List<Rhino.DocObjects.RhinoObject> missing;
            try
            {
                missing = Scene.RenderMeshCheck.FindMissingGeometry(_doc);
            }
            catch (Exception)
            {
                return true; // diagnostics only; never block navigation
            }
            if (missing.Count == 0) return true;

            RhinoApp.WriteLine("Sanderling: Creating render meshes for {0} objects... (press Esc to cancel)", missing.Count);
            Stopwatch timer = Stopwatch.StartNew();
            bool cancelled;
            using (Scene.BuildProgress progress = new Scene.BuildProgress("Sanderling: Creating render meshes",
                       () => _exitRequested || input.EscapePressed || input.OutsideClickPending,
                       percent => ShowMeshProgress(state, percent)))
            {
                Scene.RenderMeshCheck.CreateMissing(missing, progress);
                cancelled = progress.Cancelled;
            }
            state.BuildMessage = null;
            state.HudDirty = true;
            if (cancelled)
            {
                RhinoApp.WriteLine("Sanderling: Creating render meshes cancelled. The meshes created so far are kept.");
                return false;
            }

            int remaining = 0;
            try { remaining = Scene.RenderMeshCheck.FindMissing(_doc).Count; } catch (Exception) { }
            RhinoApp.WriteLine("Sanderling: Render meshes ready ({0:0} ms).", timer.Elapsed.TotalMilliseconds);
            if (remaining > 0)
            {
                RhinoApp.WriteLine("Sanderling: {0} visible objects could not be fully meshed. Rhino retries them on every frame, " +
                                   "which slows navigation down. After navigation, run SanderlingMeshCheck to select them.", remaining);
            }
            return true;
        }

        private void ShowMeshProgress(NavigationState state, int percent)
        {
            state.BuildMessage = string.Format(CultureInfo.InvariantCulture, "CREATING MESHES  {0}%   Esc to cancel", percent);
            if (!_viewDestroyed) _view.Redraw();
        }

        private NavigationController ControllerFor(NavigationMode mode)
        {
            return mode == NavigationMode.Walk ? (NavigationController)_walk : _fly;
        }

        private void PrintHelp(NavigationSettings settings, NavigationMode mode)
        {
            RhinoApp.WriteLine("Sanderling navigation started ({0} mode) - WASD Move | Q/E Up/Down (Fly) | Shift Boost | Ctrl Precision | Wheel Speed | Alt+Wheel Lens | F Fly/Walk | C Collision (Walk) | V Save view | Tab Look mode | H HUD | Esc Exit",
                               mode == NavigationMode.Walk ? "Walk" : "Fly");
            if (settings.LookMode == LookMode.Drag)
            {
                RhinoApp.WriteLine("Sanderling: Drag look mode - hold the left or right mouse button and drag to look around. Press Tab for Free look.");
            }
        }

        // ------------------------------------------------------------------
        // Rhino events: ensure a safe exit in every abnormal situation
        // ------------------------------------------------------------------

        private void SubscribeEvents()
        {
            RhinoApp.EscapeKeyPressed += OnEscapeKeyPressed;
            RhinoView.Destroy += OnViewDestroy;
            RhinoDoc.CloseDocument += OnCloseDocument;
            Command.BeginCommand += OnBeginCommand;
        }

        private void UnsubscribeEvents()
        {
            RhinoApp.EscapeKeyPressed -= OnEscapeKeyPressed;
            RhinoView.Destroy -= OnViewDestroy;
            RhinoDoc.CloseDocument -= OnCloseDocument;
            Command.BeginCommand -= OnBeginCommand;
        }

        private void RequestExit(string reason)
        {
            if (!_exitRequested && !string.IsNullOrEmpty(reason)) _exitReason = reason;
            _exitRequested = true;
        }

        private void OnEscapeKeyPressed(object sender, EventArgs e)
        {
            // Esc pressed in a dialog opened during navigation (e.g. to cancel it) must not end navigation
            if (_input != null && !_input.IsNavigationForeground) return;
            RequestExit(null);
        }

        private void OnViewDestroy(object sender, ViewEventArgs e)
        {
            if (e.View != null && e.View.RuntimeSerialNumber == _view.RuntimeSerialNumber)
            {
                _viewDestroyed = true;
                RequestExit("The navigation view was closed.");
            }
        }

        private void OnCloseDocument(object sender, DocumentEventArgs e)
        {
            if (e.DocumentSerialNumber == _doc.RuntimeSerialNumber)
            {
                _viewDestroyed = true;
                RequestExit("The document was closed.");
            }
        }

        private void OnBeginCommand(object sender, CommandEventArgs e)
        {
            string name = e.CommandEnglishName ?? string.Empty;
            if (!name.StartsWith("Sanderling", StringComparison.OrdinalIgnoreCase))
            {
                RequestExit("Another command was started (" + name + ").");
            }
        }
    }
}
