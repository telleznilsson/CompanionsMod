using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// Marcadores privados de hasta dos acompañantes contratados por el jugador que
    /// abre el mapa. Reutiliza el glifo direccional de jugadores y no activa la capa
    /// global de entidades.
    /// </summary>
    public sealed class CompanionMapLayer : MarkerMapLayer
    {
        sealed class MarkerState
        {
            public double X, Y, Z;
            public float Yaw;
            public string Name;
            public bool IsLastKnown;
        }

        readonly Dictionary<string, IServerPlayer> viewers = new Dictionary<string, IServerPlayer>();
        ICoreServerAPI sapi;
        ICoreClientAPI capi;
        CompanionsModSystem companionSystem;
        LoadedTexture companionTexture;
        MeshRef quadModel;
        List<MarkerState> clientMarkers = new List<MarkerState>();
        long lastSendMs;

        public override string Title => "Acompañantes";
        public override string LayerGroupCode => "terrain";
        public override EnumMapAppSide DataSide => EnumMapAppSide.Server;
        public override bool RequireChunkLoaded => false;

        public CompanionMapLayer(ICoreAPI api, IWorldMapManager mapSink) : base(api, mapSink)
        {
            sapi = api as ICoreServerAPI;
            capi = api as ICoreClientAPI;
            companionSystem = api.ModLoader.GetModSystem<CompanionsModSystem>();
        }

        public override void OnLoaded()
        {
            if (sapi != null) sapi.Event.RegisterGameTickListener(OnServerTick, 500);
        }

        public override void OnMapOpenedServer(IServerPlayer fromPlayer)
        {
            if (fromPlayer == null) return;
            viewers[fromPlayer.PlayerUID] = fromPlayer;
            RefreshMarkersForViewer(fromPlayer);
        }

        public override void OnMapClosedServer(IServerPlayer fromPlayer)
        {
            if (fromPlayer == null) return;
            viewers.Remove(fromPlayer.PlayerUID);
        }

        void OnServerTick(float dt)
        {
            if (sapi == null || companionSystem == null) return;
            long now = sapi.World.ElapsedMilliseconds;
            if (now - lastSendMs < 450) return;
            lastSendMs = now;

            // Actualizar las posiciones persistentes aunque el mapa esté cerrado.
            foreach (KeyValuePair<string, Entity> entry in companionSystem.GetLoadedHiredCompanionsForMap())
            {
                Entity companion = entry.Value;
                if (companion != null && companion.Alive)
                    companionSystem.UpdateCompanionMapPosition(entry.Key, companion);
            }

            foreach (IServerPlayer viewer in new List<IServerPlayer>(viewers.Values))
            {
                if (viewer != null) RefreshMarkersForViewer(viewer);
            }
        }

        void RefreshMarkersForViewer(IServerPlayer viewer)
        {
            if (viewer == null || companionSystem == null) return;
            List<MarkerState> markers = new List<MarkerState>();
            List<long> ids = companionSystem.GetHiredCompanionIds(viewer.PlayerUID);

            foreach (long id in ids)
            {
                Entity companion = sapi.World.GetEntityById(id);
                EntityBehaviorCompanion behavior = companion?.GetBehavior<EntityBehaviorCompanion>();
                if (companion != null && companion.Alive && behavior != null
                    && behavior.IsHired && behavior.OwnerUid == viewer.PlayerUID)
                {
                    companionSystem.UpdateCompanionMapPosition(viewer.PlayerUID, companion);
                    markers.Add(new MarkerState
                    {
                        X = companion.Pos.X,
                        Y = companion.Pos.Y,
                        Z = companion.Pos.Z,
                        Yaw = companion.Pos.Yaw,
                        Name = companion.GetBehavior<EntityBehaviorNameTag>()?.DisplayName ?? "Acompañante",
                        IsLastKnown = false
                    });
                }
                else if (companionSystem.TryGetLastKnownMapPosition(viewer.PlayerUID, id,
                    out CompanionsModSystem.CompanionMapPosition saved) && saved != null)
                {
                    markers.Add(new MarkerState
                    {
                        X = saved.X, Y = saved.Y, Z = saved.Z, Yaw = saved.Yaw,
                        Name = saved.Name, IsLastKnown = true
                    });
                }
            }

            SendMarkers(viewer, markers);
        }

        void SendMarkers(IServerPlayer player, List<MarkerState> markers)
        {
            if (player == null) return;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                int count = markers == null ? 0 : Math.Min(CompanionsModSystem.MaxHiredCompanionsPerPlayer, markers.Count);
                writer.Write(count);
                for (int i = 0; i < count; i++)
                {
                    MarkerState marker = markers[i];
                    writer.Write(marker.X);
                    writer.Write(marker.Y);
                    writer.Write(marker.Z);
                    writer.Write(marker.Yaw);
                    writer.Write(marker.Name ?? "Acompañante");
                    writer.Write(marker.IsLastKnown);
                }
                mapSink.SendMapDataToClient(this, player, stream.ToArray());
            }
        }

        public override void OnDataFromServer(byte[] data)
        {
            clientMarkers = new List<MarkerState>();
            if (data == null || data.Length == 0) return;
            try
            {
                using (var stream = new MemoryStream(data))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    int count = Math.Max(0, Math.Min(CompanionsModSystem.MaxHiredCompanionsPerPlayer, reader.ReadInt32()));
                    for (int i = 0; i < count; i++)
                    {
                        clientMarkers.Add(new MarkerState
                        {
                            X = reader.ReadDouble(),
                            Y = reader.ReadDouble(),
                            Z = reader.ReadDouble(),
                            Yaw = reader.ReadSingle(),
                            Name = reader.ReadString(),
                            IsLastKnown = reader.ReadBoolean()
                        });
                    }
                }
            }
            catch
            {
                clientMarkers.Clear();
            }
        }

        public override void OnMapOpenedClient()
        {
            if (capi == null) return;
            int size = (int)GuiElement.scaled(32);
            if (companionTexture == null)
            {
                using (ImageSurface surface = new ImageSurface(Format.Argb32, size, size))
                using (Context ctx = new Context(surface))
                {
                    ctx.SetSourceRGBA(0, 0, 0, 0);
                    ctx.Paint();
                    capi.Gui.Icons.DrawMapPlayer(ctx, 0, 0, size, size,
                        new double[] { 0.92, 0.58, 0.12, 1.0 },
                        new double[] { 1.00, 0.82, 0.36, 1.0 });
                    companionTexture = new LoadedTexture(capi,
                        capi.Gui.LoadCairoTexture(surface, false), size / 2, size / 2);
                }
            }
            quadModel ??= capi.Render.UploadMesh(QuadMeshUtil.GetQuad());
        }

        Vec2f GetVisibleMarkerPosition(GuiElementMap mapElem, MarkerState marker, out bool outsideView)
        {
            Vec2f viewPos = new Vec2f();
            mapElem.TranslateWorldPosToViewPos(new Vec3d(marker.X, marker.Y, marker.Z), ref viewPos);

            double width = mapElem.Bounds.InnerWidth;
            double height = mapElem.Bounds.InnerHeight;
            double marginX = Math.Max(10.0, (companionTexture?.Width ?? 32) * 0.5 + 3.0);
            double marginY = Math.Max(10.0, (companionTexture?.Height ?? 32) * 0.5 + 3.0);
            double maxX = Math.Max(1.0, width * 0.5 - marginX);
            double maxY = Math.Max(1.0, height * 0.5 - marginY);
            double dx = viewPos.X - width * 0.5;
            double dy = viewPos.Y - height * 0.5;
            double scale = 1.0;

            if (Math.Abs(dx) > maxX) scale = Math.Min(scale, maxX / Math.Abs(dx));
            if (Math.Abs(dy) > maxY) scale = Math.Min(scale, maxY / Math.Abs(dy));

            outsideView = scale < 0.999999;
            if (outsideView)
            {
                viewPos.X = (float)(width * 0.5 + dx * scale);
                viewPos.Y = (float)(height * 0.5 + dy * scale);
            }
            return viewPos;
        }

        public override void Render(GuiElementMap mapElem, float dt)
        {
            // La capa permanece visible tanto en HUD/minimapa como en el mapa grande,
            // incluso si el usuario desactiva la capa de terreno.
            if (capi == null || clientMarkers == null || clientMarkers.Count == 0
                || companionTexture == null || quadModel == null) return;

            IShaderProgram prog = capi.Render.GetEngineShader(EnumShaderProgram.Gui);
            prog.UniformMatrix("projectionMatrix", capi.Render.CurrentProjectionMatrix);
            prog.Uniform("applyColor", 0);
            prog.Uniform("extraGlow", 0);
            prog.Uniform("noTexture", 0f);
            capi.Render.GlToggleBlend(true);
            prog.Uniform("rgbaIn", ColorUtil.WhiteArgbVec);
            prog.BindTexture2D("tex2d", companionTexture.TextureId, 0);

            foreach (MarkerState marker in clientMarkers)
            {
                Vec2f viewPos = GetVisibleMarkerPosition(mapElem, marker, out _);
                float x = (float)(mapElem.Bounds.renderX + viewPos.X);
                float y = (float)(mapElem.Bounds.renderY + viewPos.Y);
                Matrixf mvMat = new Matrixf();
                mvMat.Set(capi.Render.CurrentModelviewMatrix)
                    .Translate(x, y, 60f)
                    .Scale(companionTexture.Width, companionTexture.Height, 0f)
                    .Scale(0.5f, 0.5f, 0f)
                    .RotateZ(-marker.Yaw + (180f * GameMath.DEG2RAD));
                prog.UniformMatrix("modelViewMatrix", mvMat.Values);
                capi.Render.RenderMesh(quadModel);
            }
        }

        public override void OnMouseMoveClient(MouseEvent args, GuiElementMap mapElem, StringBuilder hoverText)
        {
            if (capi == null || clientMarkers == null || hoverText == null) return;
            foreach (MarkerState marker in clientMarkers)
            {
                Vec2f viewPos = GetVisibleMarkerPosition(mapElem, marker, out bool outsideView);
                double mouseX = args.X - mapElem.Bounds.renderX;
                double mouseY = args.Y - mapElem.Bounds.renderY;
                double scale = GuiElement.scaled(7);
                if (Math.Abs(viewPos.X - mouseX) < scale && Math.Abs(viewPos.Y - mouseY) < scale)
                {
                    hoverText.AppendLine(marker.Name ?? "Acompañante");
                    if (outsideView) hoverText.AppendLine(Lang.Get("companionsmod:map-companion-outside-view"));
                    if (marker.IsLastKnown) hoverText.AppendLine(Lang.Get("companionsmod:map-companion-last-known"));
                }
            }
        }

        public override void Dispose()
        {
            companionTexture?.Dispose();
            companionTexture = null;
            quadModel?.Dispose();
            quadModel = null;
            clientMarkers.Clear();
            base.Dispose();
        }
    }
}
