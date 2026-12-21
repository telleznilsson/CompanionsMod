using System;
using System.Collections.Generic;
using System.Globalization;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    public partial class CompanionsModSystem
    {
        void RegisterCompanionCommands(ICoreServerAPI api)
        {
            IChatCommand root = api.ChatCommands.Create("companions")
                .WithDescription("Administra tus propios acompañantes contratados.")
                .RequiresPrivilege(Privilege.chat);

            root.BeginSubCommand("list")
                .WithDescription("Muestra los IDs y el estado de tus acompañantes.")
                .RequiresPlayer()
                .HandleWith(OnCompanionsListCommand)
                .EndSubCommand();

            root.BeginSubCommand("tp")
                .WithDescription("Teletransporta a tus acompañantes cargados hasta ti; ID opcional.")
                .RequiresPlayer()
                .WithArgs(api.ChatCommands.Parsers.OptionalLong("id", 0))
                .HandleWith(OnCompanionsTeleportCommand)
                .EndSubCommand();

            root.BeginSubCommand("kill")
                .WithDescription("Mata a uno de tus acompañantes cargados usando su ID.")
                .RequiresPlayer()
                .WithArgs(api.ChatCommands.Parsers.Long("id"))
                .HandleWith(OnCompanionsKillCommand)
                .EndSubCommand();

            root.BeginSubCommand("compat")
                .WithDescription("Muestra cómo interpreta el acompañante el objeto que sostienes y las reglas JSON cargadas.")
                .RequiresPlayer()
                .HandleWith(OnCompanionsCompatCommand)
                .EndSubCommand();

            root.BeginSubCommand("hostiles")
                .WithDescription("Muestra las reglas JSON de enemigos cargadas y qué entidades se tratan como hostiles. Opcional: un texto para filtrar por código (p. ej. el dominio de un mod).")
                .RequiresPlayer()
                .WithArgs(api.ChatCommands.Parsers.OptionalWord("filtro"))
                .HandleWith(OnCompanionsHostilesCommand)
                .EndSubCommand();

            root.BeginSubCommand("cancel")
                .WithDescription("Cancela el contrato de uno de tus acompañantes sin matarlo.")
                .RequiresPlayer()
                .WithArgs(api.ChatCommands.Parsers.Long("id"))
                .HandleWith(OnCompanionsCancelCommand)
                .EndSubCommand();
        }

        TextCommandResult OnCompanionsCompatCommand(TextCommandCallingArgs args)
        {
            IServerPlayer player = args?.Caller?.Player as IServerPlayer;
            if (player == null) return TextCommandResult.Error("Este comando solo puede ejecutarlo un jugador.");
            ItemStack held = player.InventoryManager?.ActiveHotbarSlot?.Itemstack;
            return TextCommandResult.Success(CompanionCompat.Describe(held));
        }

        TextCommandResult OnCompanionsHostilesCommand(TextCommandCallingArgs args)
        {
            string filter = args != null && args.ArgCount > 0 ? args[0] as string : null;
            return TextCommandResult.Success(CompanionHostiles.Describe(sapi, filter));
        }

        TextCommandResult OnCompanionsListCommand(TextCommandCallingArgs args)
        {
            IServerPlayer player = args?.Caller?.Player as IServerPlayer;
            if (player == null) return TextCommandResult.Error("Este comando solo puede ejecutarlo un jugador.");

            List<long> ids = GetHiredCompanionIds(player.PlayerUID);
            if (ids.Count == 0) return TextCommandResult.Success("No tienes acompañantes contratados.");

            var lines = new List<string> { "Tus acompañantes contratados:" };
            foreach (long id in ids)
            {
                Entity entity = sapi.World.GetEntityById(id);
                EntityBehaviorCompanion behavior = entity?.GetBehavior<EntityBehaviorCompanion>();
                if (entity == null || !entity.Alive || behavior == null || !behavior.IsHired
                    || behavior.OwnerUid != player.PlayerUID)
                {
                    lines.Add("ID " + id.ToString(CultureInfo.InvariantCulture) + ": no está cargado en este momento.");
                    continue;
                }
                string name = entity.GetBehavior<EntityBehaviorNameTag>()?.DisplayName;
                if (string.IsNullOrWhiteSpace(name)) name = "Acompañante";
                lines.Add(name + " — ID " + id.ToString(CultureInfo.InvariantCulture)
                    + " — X " + entity.Pos.X.ToString("0.0", CultureInfo.InvariantCulture)
                    + " Y " + entity.Pos.Y.ToString("0.0", CultureInfo.InvariantCulture)
                    + " Z " + entity.Pos.Z.ToString("0.0", CultureInfo.InvariantCulture));
            }
            return TextCommandResult.Success(string.Join("\n", lines));
        }

        TextCommandResult OnCompanionsTeleportCommand(TextCommandCallingArgs args)
        {
            IServerPlayer player = args?.Caller?.Player as IServerPlayer;
            if (player?.Entity == null) return TextCommandResult.Error("Este comando solo puede ejecutarlo un jugador.");

            long requestedId = args.ArgCount > 0 ? Convert.ToInt64(args[0], CultureInfo.InvariantCulture) : 0L;
            // Solo opera sobre entidades contratadas que estén cargadas actualmente.
            List<long> ids = GetHiredCompanionIds(player.PlayerUID);
            if (requestedId > 0)
            {
                if (!ids.Contains(requestedId)) return TextCommandResult.Error("Ese ID no pertenece a uno de tus contratos activos.");
                ids = new List<long> { requestedId };
            }

            int moved = 0;
            int unavailable = 0;
            int wrongDimension = 0;
            Entity owner = player.Entity;
            double yaw = owner.Pos.Yaw;
            double forwardX = -Math.Sin(yaw);
            double forwardZ = Math.Cos(yaw);
            double sideX = Math.Cos(yaw);
            double sideZ = Math.Sin(yaw);

            for (int i = 0; i < ids.Count; i++)
            {
                Entity companion = sapi.World.GetEntityById(ids[i]);
                EntityBehaviorCompanion behavior = companion?.GetBehavior<EntityBehaviorCompanion>();
                if (companion == null || !companion.Alive || behavior == null
                    || !behavior.IsHired || behavior.OwnerUid != player.PlayerUID)
                {
                    unavailable++;
                    continue;
                }
                if (companion.Pos.Dimension != owner.Pos.Dimension)
                {
                    wrongDimension++;
                    continue;
                }

                double lateral = ids.Count == 1 ? 0 : (i % 2 == 0 ? -0.9 : 0.9);
                double x = owner.Pos.X + forwardX * 2.2 + sideX * lateral;
                double z = owner.Pos.Z + forwardZ * 2.2 + sideZ * lateral;
                string uid = player.PlayerUID;
                companion.TeleportToDouble(x, owner.Pos.Y, z,
                    () => UpdateCompanionMapPosition(uid, companion));
                moved++;
            }

            if (moved == 0)
            {
                if (wrongDimension > 0) return TextCommandResult.Error("Tu acompañante está en otra dimensión; este comando no cambia dimensiones.");
                return TextCommandResult.Error("No hay acompañantes tuyos cargados para teletransportar. Consulta /companions list.");
            }

            string message = moved == 1 ? "Teletransporté 1 acompañante hasta ti." : "Teletransporté " + moved + " acompañantes hasta ti.";
            if (unavailable > 0) message += " " + unavailable + " no están cargados.";
            if (wrongDimension > 0) message += " " + wrongDimension + " están en otra dimensión.";
            return TextCommandResult.Success(message);
        }

        TextCommandResult OnCompanionsKillCommand(TextCommandCallingArgs args)
        {
            IServerPlayer player = args?.Caller?.Player as IServerPlayer;
            if (player == null) return TextCommandResult.Error("Este comando solo puede ejecutarlo un jugador.");
            long id = Convert.ToInt64(args[0], CultureInfo.InvariantCulture);
            if (!GetHiredCompanionIds(player.PlayerUID).Contains(id))
                return TextCommandResult.Error("Ese ID no pertenece a uno de tus contratos activos.");

            Entity entity = sapi.World.GetEntityById(id);
            EntityBehaviorCompanion behavior = entity?.GetBehavior<EntityBehaviorCompanion>();
            if (entity == null || !entity.Alive || behavior == null || !behavior.IsHired
                || behavior.OwnerUid != player.PlayerUID)
                return TextCommandResult.Error("Ese acompañante no está cargado o ya no está contratado por ti.");

            entity.Die(EnumDespawnReason.Death);
            return TextCommandResult.Success("Acompañante " + id.ToString(CultureInfo.InvariantCulture) + " eliminado.");
        }

        TextCommandResult OnCompanionsCancelCommand(TextCommandCallingArgs args)
        {
            IServerPlayer player = args?.Caller?.Player as IServerPlayer;
            if (player == null) return TextCommandResult.Error("Este comando solo puede ejecutarlo un jugador.");
            long id = Convert.ToInt64(args[0], CultureInfo.InvariantCulture);
            if (!GetHiredCompanionIds(player.PlayerUID).Contains(id))
                return TextCommandResult.Error("Ese ID no pertenece a uno de tus contratos activos.");

            Entity entity = sapi.World.GetEntityById(id);
            EntityBehaviorCompanion behavior = entity?.GetBehavior<EntityBehaviorCompanion>();
            if (entity == null || !entity.Alive || behavior == null
                || !behavior.CancelContractForOwner(player))
                return TextCommandResult.Error("Ese acompañante no está cargado o el contrato ya no te pertenece.");

            return TextCommandResult.Success("Contrato del acompañante " + id.ToString(CultureInfo.InvariantCulture)
                + " cancelado. El NPC sigue vivo y queda libre; su equipo se dejó en el suelo.");
        }
    }
}
