using System.Numerics;
using ImGuiNET;
using NodeRunner.App.Configuration;
using NodeRunner.App.Ui;
using NodeRunner.App.World;
using NodeRunner.Editor;
using NodeRunner.Render;

namespace NodeRunner.App;

internal sealed unsafe partial class MainForm
{
    private Rectangle SceneViewport()
    {
        var (position, size) = DockLayout.SceneArea;
        position *= UiTheme.Scale;
        size *= UiTheme.Scale;
        int x = Math.Clamp((int)MathF.Round(position.X), 0, _graphics!.Width - 1);
        int y = Math.Clamp((int)MathF.Round(position.Y), 0, _graphics.Height - 1);
        int width = Math.Clamp((int)MathF.Round(size.X), 1, _graphics.Width - x);
        int height = Math.Clamp((int)MathF.Round(size.Y), 1, _graphics.Height - y);
        return new Rectangle(x, y, width, height);
    }

    // A left click on the 3D view leaves no ImGui window focused; otherwise the keys go to the
    // focused panel unless the mouse is over the 3D view.
    private bool KeysOnSceneView()
    {
        if (_state.WorkshopShown || _state.PedShown)
            return false;
        if (!ImGui.IsWindowFocused(ImGuiFocusedFlags.AnyWindow))
            return true;
        if (ImGui.GetIO().WantCaptureMouse || !_surface.Focused)
            return false;
        return SceneViewport().Contains(_surface.PointToClient(Cursor.Position));
    }

    // The map's objects around the workshop's model, placed in the model's own space (null: not asked for).
    private List<(GpuModel Model, Matrix4x4 Transform)>? WorkshopSurroundings()
    {
        if (!(_state.WorkshopCoversMap || _state.WorkshopOpen && _state.WorkshopDetached) || !_state.WorkshopShowsMap || _state.WorkshopEntity is not { } entity
            || !Matrix4x4.Invert(entity.Transform, out var toModel))
            return null;
        float radius = _state.WorkshopViewer.Radius * 2f + WorkshopMapRadius;
        var around = _modelLayer.LoadedAround(entity.Position, radius, entity);
        for (int i = 0; i < around.Count; i++)
            around[i] = (around[i].Model, around[i].Transform * toModel);
        return around;
    }

    private const float WorkshopMapRadius = 60f; // Metres around the model, beyond its own size.

    // Starts loading when a game folder is found or changed, then builds the GPU data once it is ready.
    private void LoadWorld() =>
        _state.World.Load(_state.IsOtherGame ? null : _state.Game, _state.Settings.MapSelection, _state.Settings.HiddenScriptedMaps, _state.SaveFolder, _state.ExtraStreamFolders);

    private void DrawWorld(ColorRenderer lines, Rectangle scene)
    {
        if (_state.GameSwitchRequest is { } nextGame && !_state.Classic.IsBusy)
        {
            _state.GameSwitchRequest = null;
            SaveCamera();
            _state.Gta4Selection = null;
            _state.SwitchClassicGame(nextGame);
            RestoreCamera();
        }

        var camera = _state.Camera;
        if (scene.Width > 0 && scene.Height > 0)
            _state.ViewAspect = (float)scene.Width / scene.Height;
        var viewProjection = camera.ViewProjection(_state.ViewAspect);

        LoadWorld();
        ChooseGraphicsTier();

        // Sky behind everything, then opaque models, then the translucent navmesh, then lines.
        var settings = _state.Settings;
        // A weather the game does not have (snow outside GTA V...) shows as good weather.
        var shownWeather = Ui.WeatherChoice.Shown(settings, _state.ActiveGame);
        float fogDistance = settings.Fog ? settings.FogDistance : 0f;
        var lighting = SceneLighting.ForHour(_state.TimeOfDay, fogDistance);
        // The first trilogy and Red Dead Redemption are lit by their own files (light of each hour and weather).
        var rdrSkyhat = _state.IsRdr ? _state.Rdr.Skyhat(shownWeather) : null;
        bool ownLight = _state.IsClassic || rdrSkyhat is not null;
        if (_state.IsClassic)
        {
            lighting = _classicLighting.Apply(lighting, _state.Classic.TimeCycle, _state.TimeOfDay, camera.Position,
                ClassicLighting.SkyOf(shownWeather));
            fogDistance = lighting.FogDistance;
        }
        else if (rdrSkyhat is not null)
        {
            lighting = RdrLighting.Apply(rdrSkyhat, _state.TimeOfDay, fogDistance);
        }
        // The scene in an image of its own (HDR light, fewer pixels) when the settings ask for it, else straight into
        // the window.
        var imageOptions = SceneOptions();
        var image = imageOptions.IsUsed ? _sceneImage ??= new SceneImage(_graphics!.Device, _graphics.Context) : null;
        if (image is not null && imageOptions.Hdr)
        {
            lighting = lighting.ForHdr();
            if (settings.PhysicalSky && !_state.IsClassic)
                lighting = lighting.WithPhysicalSky();
            imageOptions = imageOptions with { Adaptation = lighting.Adaptation };
        }
        // The clouds are lit by the sun above them; the weather then dims the light on the ground (the first trilogy
        // keeps the light of its own weather files).
        var weather = CloudWeather.For(shownWeather);
        var cloudLighting = lighting;
        if (!ownLight)
        {
            lighting = lighting.WithWeather(weather);
            if (shownWeather == Weather.Thunder)
            {
                float flash = Lightning.Flash(_clock.Elapsed.TotalSeconds);
                lighting = lighting.WithFlash(flash);
                cloudLighting = cloudLighting.WithFlash(flash);
            }
            fogDistance = lighting.FogDistance;
            if (image is not null && imageOptions.Hdr)
                imageOptions = imageOptions with { Adaptation = lighting.Adaptation };
        }
        else
        {
            // The first trilogy and Red Dead Redemption keep the light of their weather files; only the rain on the
            // ground and the lightning are added.
            lighting = lighting with { Wetness = Math.Clamp(weather.Wet, 0f, 1f) };
            if (shownWeather == Weather.Thunder)
            {
                float flash = Lightning.Flash(_clock.Elapsed.TotalSeconds);
                lighting = lighting.WithFlash(flash);
                cloudLighting = cloudLighting.WithFlash(flash);
            }
        }
        UpdateRayTracing(image is not null && imageOptions.Hdr);
        _modelRenderer!.Lighting = lighting;
        _modelRenderer.CameraPosition = camera.Position;
        _modelRenderer.Time = (float)(_clock.Elapsed.TotalSeconds % 3600.0);
        _modelRenderer.Anisotropy = settings.Anisotropy;
        _timings?.MarkPart(Diagnostics.FrameTimings.Part.Setup);

        bool modelsEnabled = _state.IsLayerVisible(ModelLayer.LayerName);
        _modelLayer.SurfaceDetail = settings.SurfaceDetail && !_graphics!.IsSoftware;
        int hour = (int)_state.TimeOfDay % 24;
        if (_state.Other is { } other)
        {
            var library = other.Library;
            var models = other.Models;
            var textures = other.Textures;
            var pool = other.TexturePool;
            _modelLayer.Update(library, models, other.ModelReader,
                () => textures is null ? null : new TextureResolver(textures, other.TextureReader, pool), _modelRenderer, camera.Position,
                settings.ViewDistanceMultiplier, hour, modelsEnabled);
            _modelLayer.Doors = null;
        }
        else
        {
            _modelLayer.Update(_state.World, _modelRenderer, camera.Position, settings.ViewDistanceMultiplier, hour, modelsEnabled);
            _grassLayer.Update(_state.World, _modelRenderer, camera.Position, modelsEnabled && _state.IsLayerVisible(GrassLayer.LayerName), _state.GrassEdits);
            _state.OpenDoors.Update(_state.World.Maps);
            _modelLayer.Doors = _state.OpenDoors;
        }

        // An object being moved onto a surface is drawn only under the mouse (and is not a surface itself).
        if (_state.Placing.Moving is { } moving)
        {
            if (!_movingHidden.Contains(moving))
                _movingHidden = [moving];
            _modelLayer.Hidden = _movingHidden;
        }
        else
            _modelLayer.Hidden = _state.IsClassic ? _state.Classic.HiddenRooms(_state.Gta4Selection, camera.Position) : _state.Cutscenes.Hidden;
        _timings?.MarkPart(Diagnostics.FrameTimings.Part.MapUpdate);

        // Sun shadows: the objects seen from the sun first, into their own images.
        bool shadows = modelsEnabled && settings.Shadows;
        if (shadows)
        {
            if (_shadowMaps is not null && _shadowMaps.Size != settings.ShadowResolution)
            {
                _shadowMaps.Dispose();
                _shadowMaps = null;
            }
            _shadowMaps ??= new ShadowMaps(_graphics!.Device, _graphics.Context, settings.ShadowResolution);
            // Kept from the last frames while nothing casting a shadow changed and the view stays within them.
            var casters = _modelLayer.CastersChanged();
            _shadowMaps.Update(camera, (float)scene.Width / scene.Height, lighting.SunDirection, settings.ShadowDistance,
                casters.Edited, _state.Play.IsActive, casters.Streamed);
            _modelLayer.DrawShadows(_modelRenderer, _shadowMaps, _state.Play.IsActive ? light => _state.Play.DrawShadow(_modelRenderer, light) : null);
            _graphics!.BindBackBuffer();
            _graphics.SetViewport(scene.X, scene.Y, scene.Width, scene.Height);
        }
        _modelRenderer.Shadows = shadows ? _shadowMaps : null;
        _timings?.MarkPart(Diagnostics.FrameTimings.Part.Shadows);
        if (image is not null)
        {
            _skyRenderer!.Prepare(lighting);
            var clear = imageOptions.Hdr ? new Vector4(MathF.Pow(BackgroundColor.X, 2.2f), MathF.Pow(BackgroundColor.Y, 2.2f), MathF.Pow(BackgroundColor.Z, 2.2f), 1f)
                : BackgroundColor;
            image.Begin(imageOptions, scene.Width, scene.Height, clear);
        }
        // The scene's models are drawn shifted by a fraction of a pixel each frame for the smoothing (TAA); the editor's
        // lines are not.
        var sceneViewProjection = image?.ViewProjection(camera, (float)scene.Width / scene.Height) ?? viewProjection;
        _modelRenderer.MipBias = imageOptions.Antialiasing && image is not null ? -0.5f : 0f;

        if (settings.ShowSky)
            _skyRenderer!.Draw(sceneViewProjection, lighting, DrawClouds(sceneViewProjection, cloudLighting, weather, image, scene));
        // Play mode shows the map as the game does: always without what the occluders hide.
        bool occlusionPreview = modelsEnabled && (settings.OcclusionPreview || _state.Play.IsActive);
        _occlusionCuller.Update(_state.World, camera.Position, occlusionPreview);
        if (occlusionPreview)
            _occlusionCuller.Prepare(viewProjection, camera.Position, (float)scene.Width / scene.Height);
        _timings?.MarkPart(Diagnostics.FrameTimings.Part.SkyAndCulling);
        // The character of the play mode before the water: what is under the surface is seen through it.
        // The solid models also give their normals for the ambient occlusion, applied before the water and glass.
        bool occlusion = image is not null && imageOptions.AmbientOcclusion > 0;
        // The map's lamps at night: their light on the solid surfaces, then their glows.
        float nightLights = NightLightStrength(image, imageOptions, lighting, modelsEnabled);
        // Wet ground mirroring the buildings and lamps on screen (with the effects of the high qualities).
        // The test car's clear coat and chrome mirror them too (and the ray tracing's buildings); on the lower qualities they
        // mirror only the sky.
        bool carFinish = settings.VehicleFinish && _state.PathTest.IsActive;
        bool wetReflections = image is not null && imageOptions.Hdr && (lighting.Wetness > 0f || carFinish) && modelsEnabled && !_graphics!.IsSoftware;
        // The car or walker testing the road nodes: its solid parts with the map's, before the reflections.
        _state.PathTest.Update(_state.World, _modelRenderer, ImGuiNET.ImGui.GetIO().DeltaTime);
        if (occlusion || nightLights > 0f || wetReflections)
        {
            image!.Bind(normals: true);
            _modelRenderer.NormalsOutput = true;
        }
        void PlayerAndWater()
        {
            _state.Play.Draw(_modelRenderer, sceneViewProjection);
            _state.PathTest.DrawModel(_modelRenderer, sceneViewProjection, ModelPass.Solid, carFinish);
            if (occlusion || nightLights > 0f || wetReflections)
            {
                _modelRenderer.NormalsOutput = false;
                if (occlusion)
                    image!.ApplyOcclusion(camera, (float)scene.Width / scene.Height);
                if (nightLights > 0f)
                    _nightLights!.LightSurfaces(image!, camera, sceneViewProjection, nightLights);
            }
            _timings?.MarkPart(Diagnostics.FrameTimings.Part.Lighting);
            // One ray tracing for the water and the wet ground.
            bool waterShown = _state.IsLayerVisible(WaterLayer.LayerName);
            var traced = image is not null && _rayTracing is not null && modelsEnabled && (waterShown || wetReflections)
                ? TraceReflections(sceneViewProjection, lighting, image, waterShown, wetReflections) : null;
            _timings?.MarkPart(Diagnostics.FrameTimings.Part.RayTracing);
            if (wetReflections)
                image!.AddWetReflections(camera, (float)scene.Width / scene.Height, traced);
            else if (occlusion || nightLights > 0f)
                image!.Bind(normals: false);
            DrawWater(sceneViewProjection, lighting, scene, image, traced);
            _timings?.MarkPart(Diagnostics.FrameTimings.Part.Water);
        }
        // The grass with the solid models (it gives its normals too), before the water.
        bool grass = _state.Other is null && _state.IsLayerVisible(GrassLayer.LayerName);
        if (modelsEnabled)
            _modelLayer.Draw(_modelRenderer, sceneViewProjection, SelectedForDrawing, camera.Position, fogDistance > 0f ? fogDistance : float.PositiveInfinity,
                () =>
                {
                    _timings?.MarkPart(Diagnostics.FrameTimings.Part.Solid);
                    if (grass)
                        _grassLayer.Draw(_modelRenderer, _modelLayer, sceneViewProjection, camera.Position);
                    _timings?.MarkPart(Diagnostics.FrameTimings.Part.Grass);
                    PlayerAndWater();
                }, occlusionPreview ? _occlusionCuller : null);
        else
            PlayerAndWater();
        _timings?.MarkPart(Diagnostics.FrameTimings.Part.Translucent);

        // The car of the selected parking spot.
        var previewSpot = _state.IsLayerVisible(CarGeneratorLayer.LayerName) ? _state.SelectedCarGenerator : null;
        _state.SpotPreview.Update(_state.World, _modelRenderer, previewSpot);
        if (previewSpot?.Spot is { } shownSpot)
            _state.SpotPreview.Draw(_modelRenderer, shownSpot, _carGeneratorLayer.GroundOf(_state.World, shownSpot), sceneViewProjection);

        // The ped, animal or vehicle of the selected scenario point.
        var previewPoint = _state.SelectedScenario is { } point && _state.IsLayerVisible(ScenarioLayer.LayerName(point.Category)) ? point : null;
        _state.ScenarioClips.Update(_modelRenderer);
        _state.ScenarioPreview.Update(_state.World, _modelRenderer, _state.ScenarioClips, previewPoint);
        if (previewPoint is not null)
            _state.ScenarioPreview.Draw(_modelRenderer, previewPoint, sceneViewProjection);

        // Peds, animals and vehicles on the points the game would use at this hour.
        _state.ScenarioLife.Update(_state.World, _modelRenderer, _state.ScenarioClips, camera.Position, hour, settings.MapVersion == NodeRunner.Data.FileSystem.MapVersion.Multiplayer,
            c => _state.IsLayerVisible(ScenarioLayer.LayerName(c)), settings.ScenarioLife && !_state.IsOtherGame && _state.Cutscenes.Cutscene is null);
        _state.ScenarioLife.Draw(_modelRenderer, sceneViewProjection, previewPoint);

        // The cutscene chosen in the cutscene viewer, at its place.
        _state.Cutscenes.Update(_state.World, _modelRenderer);
        _state.Cutscenes.Draw(_modelRenderer, sceneViewProjection);

        // The vehicle recordings ticked in the recording viewer.
        _state.Recordings.Update(_state.World, _modelRenderer, lines);
        _state.Recordings.DrawModels(_modelRenderer, sceneViewProjection);

        // Its glass.
        _state.PathTest.DrawModel(_modelRenderer, sceneViewProjection, ModelPass.Translucent, carFinish);

        // The object about to be placed, under the mouse.
        if (!_state.Play.IsActive)
        {
            DrawPlacementGhost(sceneViewProjection);
            DrawMergeGhosts(sceneViewProjection);
        }
        _timings?.MarkPart(Diagnostics.FrameTimings.Part.Extras);

        if (nightLights > 0f)
        {
            image!.Bind(normals: false);
            _nightLights!.DrawCoronas(image, camera, sceneViewProjection, nightLights, fogDistance);
        }
        // Rain or snow falling around the camera.
        if (shownWeather is Weather.Rain or Weather.Thunder or Weather.Snow)
        {
            image?.Bind(normals: false);
            _precipitation ??= new PrecipitationRenderer(_graphics!.Device, _graphics.Context);
            _precipitation.Draw(shownWeather, weather, lighting, camera, sceneViewProjection, image?.Height ?? scene.Height,
                settings.CloudQuality <= 1 ? 0.5f : 1f);
        }
        if (image is not null && imageOptions.Hdr && settings.SunRays && settings.ShowSky && lighting.Sun.Z > -0.02f)
        {
            // Sunlight through the air: warmer when low.
            var rays = (lighting.PhysicalSky ? lighting.SunTint : Vector3.One) * lighting.SunColor * (1f - lighting.NightLights);
            image.AddSunRays(camera, sceneViewProjection, Vector3.Normalize(lighting.Sun), rays, Math.Clamp(settings.SunRayStrength, 0f, 1f));
        }
        _timings?.MarkPart(Diagnostics.FrameTimings.Part.Effects);

        // The finished image into the window's 3D view, with its depth: the editor's lines below are hidden behind
        // the models as before.
        if (image is not null)
        {
            image.Process();
            _graphics!.BindBackBuffer();
            _graphics.SetViewport(scene.X, scene.Y, scene.Width, scene.Height);
            image.Show();
        }
        _timings?.MarkPart(Diagnostics.FrameTimings.Part.Finish);

        _state.Recordings.DrawLines(lines, viewProjection, camera.Position);
        _state.PathTest.DrawLines(lines, viewProjection, camera.Position);

        // The navmesh tool shows the navmesh even when its layer is hidden.
        bool navMeshTool = _state.Tool == TransformTool.NavMesh;
        _navMeshLayer.Update(_state.World, lines, camera.Position, _state.Settings.NavMeshRadius, NavMeshShown || navMeshTool,
            _state.NavMeshSource, _state.NavMeshEdits);
        _navMeshLayer.Draw(lines, viewProjection, camera.Position, NavMeshSurfaceShown,
            _state.IsLayerVisible(NavMeshLayer.OutlinesLayer) || (navMeshTool && !NavMeshShown));
        if (navMeshTool || NavMeshShown)
            _navMeshLayer.DrawSelection(lines, viewProjection, camera.Position, _state.SelectedNavPolygons, _state.NavSelectionVersion);
        bool collisionsEnabled = CollisionLayer.Surfaces.Any(s => _state.IsLayerVisible(CollisionLayer.LayerName(s)));
        // The collision tool shows the collision even when its layer is hidden.
        bool collisionTool = _state.Tool == TransformTool.Collision;
        _collisionLayer.Update(_state.World, lines, camera.Position, _state.Settings.CollisionRadius, collisionsEnabled || collisionTool,
            _state.Settings.CollisionKind, _state.CollisionEdits);
        _collisionLayer.Draw(lines, viewProjection, camera.Position,
            s => _state.IsLayerVisible(CollisionLayer.LayerName(s)) || (collisionTool && !collisionsEnabled));
        if (_state.IsClassic && _state.Classic.Game is var classicGame)
        {
            _classicCollisionLayer.Update(_state.Classic.Scene, _state.Classic.Files, classicGame, lines, camera.Position,
                _state.Settings.CollisionRadius, collisionsEnabled);
            _classicCollisionLayer.Draw(lines, viewProjection, camera.Position, s => _state.IsLayerVisible(CollisionLayer.LayerName(s)));
        }
        if (collisionTool)
            _collisionLayer.DrawSelection(lines, viewProjection, camera.Position, _state.SelectedCollision, _state.CollisionSelectionVersion,
                _state.CollisionDragPreview);
        if (_state.IsOtherGame)
            _pathNodeLayer.UpdateGta4(_state.IsGta4 ? _state.Gta4.PathAreas : null, lines);
        else
            _pathNodeLayer.Update(_state.World, lines, deferChanges: _ui.IsGizmoDragging || ImGui.IsAnyItemActive());
        _pathNodeLayer.Draw(lines, viewProjection, camera.Position, c => _state.IsLayerVisible(PathNodeLayer.LayerName(c)));
        bool entitiesEnabled = EntityBoxLayer.Categories.Any(c => _state.IsLayerVisible(EntityBoxLayer.LayerName(c)));
        if (_state.IsOtherGame)
        {
            var gta4Boxes = _state.IsGta4 ? _state.Gta4.MapBoxes : null;
            _entityBoxLayer.Update(gta4Boxes, gta4Boxes is null ? null : gta4Boxes.Around, 0, lines, camera.Position, _state.Settings.EntityRadius,
                entitiesEnabled);
            if (_state.IsGta4)
                ShowGta4Map(gta4Boxes);
            else if (_state.IsManhunt2)
                ShowManhuntStart();
            else
                ShowClassicMap(_state.Other?.Library, _state.IsRdr ? "armadillo" : null);
        }
        else
        {
            _entityBoxLayer.Update(_state.World, lines, camera.Position, _state.Settings.EntityRadius, entitiesEnabled);
        }
        _entityBoxLayer.Draw(lines, viewProjection, camera.Position, c => _state.IsLayerVisible(EntityBoxLayer.LayerName(c)));
        bool roomsEnabled = RoomLayer.Parts.Any(p => _state.IsLayerVisible(RoomLayer.LayerName(p)));
        _roomLayer.Update(_state.World, lines, camera.Position, roomsEnabled);
        _roomLayer.Draw(lines, viewProjection, camera.Position, p => _state.IsLayerVisible(RoomLayer.LayerName(p)));
        bool occlusionEnabled = OcclusionLayer.Parts.Any(p => _state.IsLayerVisible(OcclusionLayer.LayerName(p)));
        _occlusionLayer.Update(_state.World, lines, camera.Position, occlusionEnabled);
        _occlusionLayer.Draw(lines, viewProjection, camera.Position, p => _state.IsLayerVisible(OcclusionLayer.LayerName(p)));
        bool carGeneratorsEnabled = _state.IsLayerVisible(CarGeneratorLayer.LayerName);
        _carGeneratorLayer.Update(_state.World, lines, camera.Position, carGeneratorsEnabled);
        if (carGeneratorsEnabled)
            _carGeneratorLayer.Draw(lines, viewProjection, camera.Position);
        bool timecycleEnabled = _state.IsLayerVisible(TimecycleLayer.LayerName);
        _timecycleLayer.Update(_state.World, lines, camera.Position, timecycleEnabled);
        if (timecycleEnabled)
            _timecycleLayer.Draw(lines, viewProjection, camera.Position);
        bool lodLightsEnabled = _state.IsLayerVisible(LodLightLayer.LayerName);
        _lodLightLayer.Update(_state.World, lines, camera.Position, lodLightsEnabled);
        if (lodLightsEnabled)
            _lodLightLayer.Draw(lines, viewProjection, camera.Position);

        bool audioZonesEnabled = _state.IsLayerVisible(AudioZoneLayer.ZonesLayerName);
        bool audioEmittersEnabled = _state.IsLayerVisible(AudioZoneLayer.EmittersLayerName);
        _audioZoneLayer.Update(_state, lines, camera.Position, audioZonesEnabled, audioEmittersEnabled);
        if (audioZonesEnabled || audioEmittersEnabled)
            _audioZoneLayer.Draw(lines, viewProjection, camera.Position, new Vector2(scene.Width, scene.Height));

        bool trainTracksEnabled = _state.IsLayerVisible(TrainTrackLayer.LayerName);
        _trainTrackLayer.Update(trainTracksEnabled ? _state.TrainTracks : null, lines, trainTracksEnabled);
        if (trainTracksEnabled)
            _trainTrackLayer.Draw(lines, viewProjection, camera.Position, new Vector2(scene.Width, scene.Height));

        _scenarioLayer.Update(_state.World, lines);
        _scenarioLayer.Draw(lines, viewProjection, camera.Position, c => _state.IsLayerVisible(ScenarioLayer.LayerName(c)));

        if (_state.Settings.ShowGrid)
        {
            var gridColor = _state.Settings.GridColor is [var r, var g, var b, var a] ? new Vector4(r, g, b, a) : WorldGrid.DefaultColor;
            float fadeDistance = WorldGrid.AddTo(lines, camera.Position, _state.Settings.GridSpacing, gridColor);
            lines.Flush(viewProjection, camera.Position, fadeDistance);
        }

        _timings?.MarkPart(Diagnostics.FrameTimings.Part.Layers);
        // Play mode: the map as in the game, without the editor's marks.
        if (_state.Play.IsActive)
            return;
        DrawSelectionBox(lines, viewProjection);
        DrawPlacementBox(lines);
        DrawMergeBoxes(lines);
        if (_state.World.PathNetwork is { } pathNetwork)
            PathNodeLayer.DrawSelected(lines, pathNetwork, _state.SelectedPathNodes, viewProjection, camera.Position);
        if (_state.SelectedScenario is { } selectedScenario)
            ScenarioLayer.DrawSelected(lines, selectedScenario, viewProjection, camera.Position);
        if (_state.SelectedOccluder is { } selectedOccluder)
            _occlusionLayer.DrawSelected(lines, selectedOccluder, viewProjection, camera.Position);
        if (_state.SelectedCarGenerator?.Spot is { } selectedSpot)
            _carGeneratorLayer.DrawSelected(lines, _state.World, selectedSpot, viewProjection, camera.Position);
        if (_state.SelectedTimecycle?.Zone is { } selectedZone)
            TimecycleLayer.DrawSelected(lines, selectedZone, viewProjection, camera.Position);
        if (_state.SelectedLodLight is { } selectedLight)
            LodLightLayer.DrawSelected(lines, selectedLight, viewProjection, camera.Position);
        if (_state.SelectedAudio is { } selectedAudio)
            AudioZoneLayer.DrawSelected(lines, selectedAudio, viewProjection, camera.Position);
        if (_state.SelectedTrainNode is { } selectedTrainNode)
            TrainTrackLayer.DrawSelected(lines, selectedTrainNode, _state.SelectedTrainNodes, viewProjection, camera.Position);
        DrawDeletionPreview(lines, viewProjection);
        DrawCollisionPreview(lines, viewProjection);
        DrawMarker(lines, viewProjection);
        _timings?.MarkPart(Diagnostics.FrameTimings.Part.Marks);
    }

    // Brightness of the map's lamps (0: not drawn): HDR image only, at night, GTA V's, GTA IV's or Red Dead Redemption's
    // map.
    private float NightLightStrength(SceneImage? image, SceneImageOptions options, SceneLighting lighting, bool modelsEnabled)
    {
        var settings = _state.Settings;
        if (image is null || !options.Hdr || !settings.NightLights || !modelsEnabled || _state.IsClassic || lighting.NightLights < 0.01f)
            return 0f;
        _nightLights ??= new NightLights(_graphics!.Device, _graphics.Context);
        var lightsOf = _state.IsGta4 ? _state.Gta4.Scene : null;
        var rdr = _state.IsRdr ? _state.Rdr.Scene : null;
        var library = _state.IsRdr ? rdr?.Library : _state.IsGta4 ? lightsOf?.Library : _state.World.Maps;
        if (_nightLightField.Update(library, (int)_state.TimeOfDay % 24, lightsOf?.Definitions, rdr?.Lights) is { } lights)
            _nightLights.SetLights(lights);
        return lighting.NightLights * Math.Clamp(settings.NightLightStrength, 0f, 2f);
    }

    // The clouds into their own image (null: none or not ready), then the scene's image (or the window) bound again.
    private Vortice.Direct3D11.ID3D11ShaderResourceView? DrawClouds(Matrix4x4 viewProjection, SceneLighting lighting, CloudWeather weather,
        SceneImage? image, Rectangle scene)
    {
        int quality = Math.Clamp(_state.Settings.CloudQuality, 0, 3);
        if (quality == 0)
            return null;
        if (_graphics!.IsSoftware)
            quality = 1;
        _cloudRenderer ??= new CloudRenderer(_graphics.Device, _graphics.Context);
        int width = image?.Width ?? scene.Width, height = image?.Height ?? scene.Height;
        var clouds = _cloudRenderer.Render(viewProjection, _state.Camera.Position, lighting, weather, width, height, quality,
            moving: image is not null && image.Options.Antialiasing);
        if (image is not null)
        {
            image.Bind(normals: false);
        }
        else
        {
            _graphics.BindBackBuffer();
            _graphics.SetViewport(scene.X, scene.Y, scene.Width, scene.Height);
        }
        return clouds;
    }

    // What the scene's own image does, from the display settings (software rendering: the simple rendering only).
    private SceneImageOptions SceneOptions()
    {
        var settings = _state.Settings;
        bool allowed = !_graphics!.IsSoftware;
        return new SceneImageOptions
        {
            Hdr = allowed && settings.HdrRendering,
            Scale = allowed ? Math.Clamp(settings.RenderScale, 0.5f, 1f) : 1f,
            Exposure = Math.Clamp(settings.Exposure, 0.2f, 4f),
            Sharpness = Math.Clamp(settings.Sharpness, 0f, 1f),
            Antialiasing = allowed && settings.Antialiasing,
            AmbientOcclusion = allowed ? Math.Clamp(settings.AmbientOcclusion, 0, 2) : 0,
            OcclusionStrength = Math.Clamp(settings.OcclusionStrength, 0f, 2f),
            Bloom = settings.Bloom ? Math.Clamp(settings.BloomStrength, 0f, 1f) : 0f,
        };
    }

    // The first time (and after the display settings are reset), the effects are chosen for this PC's graphics card;
    // a new installation also gets the distances of that preset.
    private void ChooseGraphicsTier()
    {
        var settings = _state.Settings;
        if (settings.GraphicsTierChosen || _graphics is null)
            return;
        var preset = QualityPreset.ForCard(_graphics.IsSoftware, _graphics.DedicatedVideoMemory());
        if (settings.Camera is null)
            preset.ApplyTo(settings);
        else
            preset.ApplyEffectsTo(settings);
        settings.GraphicsTierChosen = true;
        _state.SaveSettings();
    }

    private bool _gta4CameraPending;

    // Once the GTA IV map is read, in a first GTA IV session: the camera is moved above the centre of Liberty City.
    private void ShowGta4Map(Gta4MapBoxes? boxes)
    {
        if (boxes is null || boxes.Count == 0 || !_gta4CameraPending)
            return;
        _gta4CameraPending = false;
        var center = (boxes.Min + boxes.Max) * 0.5f;
        _state.Camera.Position = new Vector3(center.X, center.Y - 400f, 350f);
        _state.Camera.LookAt(new Vector3(center.X, center.Y, 0f));
    }

    // A first session of a trilogy game starts above the middle of its city, of Red Dead Redemption above a town.
    private void ShowClassicMap(NodeRunner.Data.Maps.MapLibrary? library, string? town = null)
    {
        if (library is null || !_gta4CameraPending)
            return;
        _gta4CameraPending = false;
        uint townHash = town is null ? 0 : NodeRunner.Data.Hashing.Joaat.Hash(town);
        if (library.Maps.FirstOrDefault(m => town is not null && m.NameHash == townHash && m.Entities.Count > 0) is { } place)
        {
            // The middle of the objects placed one by one (the town's roads, already in place, reach far away).
            var placed = place.Entities.Where(e => e.Position != Vector3.Zero).Select(e => e.Position).ToList();
            var middle = placed.Count == 0 ? (place.EntitiesExtentsMin + place.EntitiesExtentsMax) * 0.5f
                : new Vector3(Median(placed, p => p.X), Median(placed, p => p.Y), Median(placed, p => p.Z));
            _state.Camera.Position = middle + new Vector3(0f, -250f, 150f);
            _state.Camera.LookAt(middle);
            return;
        }
        var outside = library.Maps.Where(m => m.Entities.Count > 0).ToList();
        if (outside.Count == 0)
            return;
        var center = outside.Select(m => (m.EntitiesExtentsMin + m.EntitiesExtentsMax) * 0.5f).Aggregate((a, b) => a + b) / outside.Count;
        _state.Camera.Position = new Vector3(center.X, center.Y - 400f, 350f);
        _state.Camera.LookAt(new Vector3(center.X, center.Y, 0f));
    }

    // Manhunt 2: the camera at the player's eyes where the level starts, the first time and at each level opened.
    private void ShowManhuntStart()
    {
        if (_gta4CameraPending)
        {
            _gta4CameraPending = false;
            _state.Manhunt2.GoToStart();
        }
        if (_state.Manhunt2.TakeStart() is not { } start)
            return;
        var eyes = start.Position + new Vector3(0f, 0f, 1.6f);
        var ahead = Vector3.Transform(Vector3.UnitY, start.Rotation);
        ahead.Z = 0f;
        if (ahead.LengthSquared() < 1e-4f)
            ahead = Vector3.UnitY;
        _state.Camera.Position = eyes;
        _state.Camera.LookAt(eyes + Vector3.Normalize(ahead) * 10f - new Vector3(0f, 0f, 1f));
    }

    private static float Median(List<Vector3> points, Func<Vector3, float> axis)
    {
        var values = points.Select(axis).Order().ToList();
        return values[values.Count / 2];
    }

    // Sea, lakes and rivers, then the water meshes of the models (pools, fountains), over the solid models (whose
    // depth tells how much water is crossed).
    // Wrapped every hour, so the time stays precise enough for the waves.
    private float WaterTime => (float)(_clock.Elapsed.TotalSeconds % 3600.0);

    private void UpdateWaterSurfaces()
    {
        var water = _state.Other is { } other ? other.Water : _state.World.Water;
        // The project's water changes: applied once a field or handle is let go (the wave zones take a moment to make).
        bool editsChanged = water is { Sources.Count: > 0 } && _state.Other is null
            && (!ReferenceEquals(water, _waterEditsShown.Water) || !ReferenceEquals(_state.WaterEdits, _waterEditsShown.Edits)
                || _state.WaterEdits.Revision != _waterEditsShown.Revision);
        if (editsChanged && (!ReferenceEquals(water, _waterShown) || !ImGui.IsAnyItemActive() && !_ui.IsGizmoDragging))
        {
            _waterEditsShown = (water, _state.WaterEdits, _state.WaterEdits.Revision);
            water!.Apply(_state.WaterEdits);
            if (ReferenceEquals(water, _waterShown))
                _waterRenderer!.UpdateGeometry(water);
        }
        if (!ReferenceEquals(water, _waterShown))
        {
            _waterShown = water;
            _waterRenderer!.SetSurfaces(water);
        }
    }

    // traced: the ray-traced reflections (TraceReflections), null for those of what is on screen.
    private void DrawWater(Matrix4x4 viewProjection, SceneLighting lighting, Rectangle scene, SceneImage? image,
        Vortice.Direct3D11.ID3D11ShaderResourceView? traced)
    {
        UpdateWaterSurfaces();
        if (!_state.IsLayerVisible(WaterLayer.LayerName))
            return;
        float time = WaterTime;
        bool waves3D = _state.Settings.WaterWaves;
        bool modelsShown = _state.IsLayerVisible(ModelLayer.LayerName);
        if (image is not null)
        {
            var depth = image.CopyDepth();
            var viewport = new Vector4(0f, 0f, image.Width, image.Height);
            _waterRenderer!.Begin(viewProjection, _state.Camera, lighting, time, depth,
                _state.Settings.WaterReflections ? image.CopyColor() : null, viewport, waves3D, traced);
        }
        else
            _waterRenderer!.Begin(viewProjection, _state.Camera, lighting, time, _graphics!.CopyDepth(),
                _state.Settings.WaterReflections ? _graphics.CopyColor() : null, new Vector4(scene.X, scene.Y, scene.Width, scene.Height), waves3D);
        _waterRenderer.DrawSurfaces();
        if (modelsShown)
            _modelLayer.DrawWater(_waterRenderer);
        _waterRenderer.End();
    }

    // Longest reflected ray followed, and how far around the camera the objects are mirrored (m).
    private const float LongestReflectedRay = 3000f;
    private const float MirroredRadius = 1500f;

    // The ray-traced reflections on when asked for and possible (HDR image, a card with DXR 1.1), else off: the water
    // keeps the reflections of what is on screen.
    private void UpdateRayTracing(bool hdrImage)
    {
        bool wanted = _state.Settings.RayTracedReflections && _state.Settings.WaterReflections && hdrImage && !_graphics!.IsSoftware;
        if (wanted && _rayTracing is null && _state.RayTracingProblem is null)
        {
            _rayTracing = RayTracedReflections.TryCreate(_graphics!.Device, _graphics.Context, out var problem);
            if (_rayTracing is null)
            {
                _state.RayTracingProblem = problem ?? "?";
                Diagnostics.ErrorLog.Add(L("Reflets en ray tracing"), _state.RayTracingProblem);
            }
            else
            {
                long budget = _graphics.VideoMemoryBudget();
                _rayTracing.MemoryLimit = budget > 0 ? Math.Clamp(budget / 4, 256L << 20, 1536L << 20) : 1024L << 20;
                var rays = _rayTracing;
                _state.RayTracingInfo = () => (rays.ReadyModelCount, rays.WaitingModelCount, rays.ByteSize);
            }
        }
        else if (!wanted && _rayTracing is not null)
        {
            StopRayTracing();
        }
        _modelLayer.RayGeometry = _rayTracing is not null;
    }

    private void StopRayTracing()
    {
        _rayTracing?.Dispose();
        _rayTracing = null;
        _state.RayTracingInfo = null;
    }

    // Where the reflected ray of each wet pixel, then of each water pixel in front of it, starts and goes; then those
    // rays followed through the objects around the camera: the colour found (null: nothing traced, the water and the
    // ground mirror what is on screen).
    private Vortice.Direct3D11.ID3D11ShaderResourceView? TraceReflections(Matrix4x4 viewProjection, SceneLighting lighting, SceneImage image,
        bool water, bool wetGround)
    {
        var rays = _rayTracing!;
        try
        {
            _modelLayer.AddRayInstances(rays, _state.Camera.Position, MirroredRadius);
            _timings?.MarkPart(Diagnostics.FrameTimings.Part.RayList);
            // One ray for four pixels: the reflection is softened by the waves and the rain anyway.
            int width = (image.Width + 1) / 2, height = (image.Height + 1) / 2;
            var (starts, directions) = rays.Targets(width, height);
            if (wetGround)
                image.WriteWetRayStarts(_state.Camera, (float)image.Width / image.Height, starts, directions, width, height);
            _timings?.MarkPart(Diagnostics.FrameTimings.Part.RayStarts);
            if (water)
            {
                UpdateWaterSurfaces();
                _waterRenderer!.Begin(viewProjection, _state.Camera, lighting, WaterTime, image.CopyDepth(), null,
                    new Vector4(0f, 0f, image.Width, image.Height), _state.Settings.WaterWaves);
                _waterRenderer.BeginRayStarts(starts, directions, width, height);
                _waterRenderer.DrawSurfaces();
                _modelLayer.DrawWater(_waterRenderer);
                _waterRenderer.End();
            }
            _timings?.MarkPart(Diagnostics.FrameTimings.Part.RayWater);
            var traced = rays.Trace(lighting, _state.Camera.Position, LongestReflectedRay, _state.Settings.Shadows);
            _timings?.MarkPart(Diagnostics.FrameTimings.Part.RayTrace);
            return traced;
        }
        catch (Exception e)
        {
            // Graphics card lost or out of memory: back to the reflections of what is on screen.
            _state.RayTracingProblem = e.Message;
            Diagnostics.ErrorLog.Add(L("Reflets en ray tracing"), e);
            StopRayTracing();
            return null;
        }
        finally
        {
            image.Bind(normals: false);
        }
    }

    // Pieces the export will remove: collision in red, occluders in blue.
    private readonly CutPreview _collisionPreview = new(new Vector3(1f, 0.15f, 0.1f), new Vector3(1f, 0.35f, 0.25f));
    private readonly CutPreview _occlusionPreview = new(new Vector3(0.2f, 0.55f, 1f), new Vector3(0.45f, 0.75f, 1f));

    // While the export window lists them: the collision pieces and occluders that will be removed, translucent with
    // their outlines.
    private void DrawCollisionPreview(ColorRenderer lines, Matrix4x4 viewProjection)
    {
        var camera = _state.Camera.Position;
        bool collisionHovered = _state.CollisionPreviewHovered is not null;
        bool occlusionHovered = _state.OcclusionPreviewHovered is not null;
        _collisionPreview.Draw(lines, viewProjection, camera, _state.CollisionPreview, _state.CollisionPreviewHovered, occlusionHovered, c => c.Triangles);
        _occlusionPreview.Draw(lines, viewProjection, camera, _state.OcclusionPreview, _state.OcclusionPreviewHovered, collisionHovered, c => c.Preview);
    }

    private void DisposeCollisionPreview()
    {
        _collisionPreview.Dispose();
        _occlusionPreview.Dispose();
    }

    // Removed pieces of a list of files, as translucent surfaces (lit or faint) and outlines, rebuilt when the list
    // changes.
    private sealed class CutPreview(Vector3 color, Vector3 edgeColor) : IDisposable
    {
        private readonly Vector4 _surfaceColor = new(color, 0.4f);
        private readonly Vector4 _faintColor = new(color, 0.1f);
        private readonly Vector4 _edgeColor = new(edgeColor, 0.95f);
        private object? _source;
        private readonly List<(object Cut, ColorMesh? Surface, ColorMesh? Faint, ColorMesh? Edges)> _meshes = new();

        public void Draw<T>(ColorRenderer lines, Matrix4x4 viewProjection, Vector3 camera, IReadOnlyList<T>? cuts, T? hovered,
            bool otherHovered, Func<T, IReadOnlyList<Vector3>> triangles) where T : class
        {
            if (!ReferenceEquals(cuts, _source))
            {
                _source = cuts;
                Dispose();
                foreach (var cut in cuts ?? [])
                {
                    var surface = new TriangleBatch();
                    var faint = new TriangleBatch();
                    var edges = new LineBatch();
                    var points = triangles(cut);
                    for (int i = 0; i + 2 < points.Count; i += 3)
                    {
                        var (a, b, c) = (points[i], points[i + 1], points[i + 2]);
                        surface.AddTriangle(a, b, c, _surfaceColor);
                        faint.AddTriangle(a, b, c, _faintColor);
                        edges.AddLine(a, b, _edgeColor);
                        edges.AddLine(b, c, _edgeColor);
                        edges.AddLine(c, a, _edgeColor);
                    }
                    _meshes.Add((cut, lines.CreateMesh(surface), lines.CreateMesh(faint), lines.CreateMesh(edges)));
                }
            }

            foreach (var (cut, surface, faint, edges) in _meshes)
            {
                bool lit = hovered is null ? !otherHovered : ReferenceEquals(hovered, cut);
                if ((lit ? surface : faint) is { } mesh)
                    lines.Draw(mesh, viewProjection, camera);
                if (lit && edges is not null)
                    lines.Draw(edges, viewProjection, camera);
            }
        }

        public void Dispose()
        {
            foreach (var (_, surface, faint, edges) in _meshes)
            {
                surface?.Dispose();
                faint?.Dispose();
                edges?.Dispose();
            }
            _meshes.Clear();
        }
    }

    private static readonly Vector4 DeletionColor = new(1f, 0.25f, 0.2f, 1f);

    // While a deletion waits for confirmation: the boxes of every object that would go, in red, visible through
    // walls.
    private void DrawDeletionPreview(ColorRenderer lines, Matrix4x4 viewProjection)
    {
        if (_state.PendingDeletion is not { } plan || _state.World.Maps is not { } library)
            return;
        foreach (var entity in plan.Entities)
        {
            if (library.GetArchetype(entity.ArchetypeHash) is { } archetype)
                lines.AddBox(archetype.BoundsMin, archetype.BoundsMax, entity.Transform, DeletionColor);
        }
        lines.Flush(viewProjection, _state.Camera.Position, onTop: true);
    }

    // The selected objects of the map shown (GTA V, or the one GTA IV object).
    // None in play mode: no tint, and the occluders hide them as the others.
    private IReadOnlyList<Data.Maps.MapEntity> SelectedForDrawing =>
        _state.Play.IsActive ? [] : !_state.IsOtherGame ? _state.SelectedEntities : _state.Gta4Selection is { } gta4 ? [gta4] : [];

    private void DrawSelectionBox(ColorRenderer lines, Matrix4x4 viewProjection)
    {
        var selected = SelectedForDrawing;
        if (selected.Count == 0 || _state.ShownMaps is not { } library)
            return;
        for (int i = 0; i < selected.Count; i++)
        {
            var entity = selected[i];
            if (library.GetArchetype(entity.ArchetypeHash) is { } archetype)
                lines.AddBox(archetype.BoundsMin, archetype.BoundsMax,
                    !_state.IsOtherGame && _state.OpenDoors.TryGetPose(entity, out var opened) ? opened * entity.Transform : entity.Transform,
                    i == selected.Count - 1 ? SelectionBoxColor : SecondarySelectionBoxColor);
        }
        // How the selected doors open.
        if (!_state.IsOtherGame && _state.World.Names is { } names)
        {
            foreach (var door in selected.Take(MaxDoorArcs))
            {
                if (library.GetArchetype(door.ArchetypeHash) is not { } type || !Doors.IsDoor(names.TryGet(door.ArchetypeHash)))
                    continue;
                var transform = door.Transform;
                var tuning = _state.World.DoorTunings?.OfModel(door.ArchetypeHash);
                var (min, max) = DoorShape.Swing(tuning);
                var shape = DoorShape.Of(type, names.TryGet(door.ArchetypeHash));
                // Where the door touches a wall or furniture: the part of the arc it cannot reach, in red. Checked for
                // the last selected door only (it reads the collision around it).
                if (shape.Kind == DoorKind.Hinged && door == selected[^1] && _state.OpenDoors.ClearanceOf(door, _state) is { Blocked: true } clear)
                {
                    foreach (var (from, to) in shape.Lines(clear.ReachedMin, clear.ReachedMax))
                        lines.AddLine(Vector3.Transform(from, transform), Vector3.Transform(to, transform), DoorArcColor);
                    foreach (var (wanted, reached) in new[] { (clear.WantedMin, clear.ReachedMin), (clear.WantedMax, clear.ReachedMax) })
                    {
                        if (!DoorClearance.IsBlocked(wanted, reached))
                            continue;
                        foreach (var (from, to) in shape.Lines(MathF.Min(wanted, reached), MathF.Max(wanted, reached)).Take(DoorShape.ArcSegments))
                            lines.AddLine(Vector3.Transform(from, transform), Vector3.Transform(to, transform), DoorBlockedColor);
                    }
                }
                else
                {
                    foreach (var (from, to) in shape.Lines(min, max))
                        lines.AddLine(Vector3.Transform(from, transform), Vector3.Transform(to, transform), DoorArcColor);
                }
                // Where vehicles or people make the door open by itself.
                if (tuning is { HasTriggerBox: true })
                    lines.AddBox(tuning.TriggerBoxMin, tuning.TriggerBoxMax, transform, DoorTriggerColor);
            }
        }
        // The opening about to be cut through a building, and the room behind it.
        if (!_state.IsOtherGame && _state.OpeningTool is { Current: { } opening } openingTool)
        {
            foreach (var (from, to) in opening.Edges())
                lines.AddLine(from, to, DoorBlockedColor);
            var plan = Editor.BuildingOpening.Make(opening, openingTool.RoomSize);
            var room = Matrix4x4.CreateFromQuaternion(plan.Orientation) * Matrix4x4.CreateTranslation(plan.Position);
            lines.AddBox(plan.Room.BoundsMin, plan.Room.BoundsMax, room, DoorArcColor);
        }
        lines.Flush(viewProjection, _state.Camera.Position, onTop: true);
    }

    private const int MaxDoorArcs = 40;
    private static readonly Vector4 DoorArcColor = new(0.35f, 1f, 0.55f, 0.9f);
    private static readonly Vector4 DoorTriggerColor = new(1f, 0.8f, 0.25f, 0.8f);
    private static readonly Vector4 DoorBlockedColor = new(1f, 0.3f, 0.25f, 0.95f);

    private static readonly Vector4 MarkerColor = new(0.30f, 0.55f, 1f, 1f);

    private void DrawMarker(ColorRenderer lines, Matrix4x4 viewProjection)
    {
        if (_state.Marker is not var (p, facing))
            return;
        lines.AddLine(p, p + new Vector3(0, 0, 4f), MarkerColor);
        lines.AddLine(p - new Vector3(1f, 0, 0), p + new Vector3(1f, 0, 0), MarkerColor);
        lines.AddLine(p - new Vector3(0, 1f, 0), p + new Vector3(0, 1f, 0), MarkerColor);
        if (facing is { } f)
        {
            var dir = new Vector3(f.X, f.Y, 0f);
            var side = new Vector3(-f.Y, f.X, 0f);
            var tip = p + dir * 2.5f;
            lines.AddLine(p, tip, MarkerColor);
            lines.AddLine(tip, tip - dir * 0.7f + side * 0.5f, MarkerColor);
            lines.AddLine(tip, tip - dir * 0.7f - side * 0.5f, MarkerColor);
        }
        lines.Flush(viewProjection, _state.Camera.Position, onTop: true);
    }
}
