using System;
using LocalBossSim.Core;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent.ItemDropRules;
using Terraria.ID;
using Terraria.ModLoader;

namespace LocalBossSim.Hooks
{
	internal static class EntityHooks
	{
		private static int dotOwner = -1;

		public static void Register()
		{
			On_NPC.UpdateNPC += UpdateNPC;
			On_Projectile.Update += UpdateProjectile;
			On_NPC.StrikeNPC_HitInfo_bool_bool += StrikeNPC;
			On_NPC.checkDead += CheckDead;
			On_NPC.HitEffect_HitInfo += HitEffect;
			On_NPC.Transform += Transform;
			On_NPC.SetDefaults += NPCSetDefaults;
			On_NPC.ScaleStats += ScaleStats;
			On_Projectile.SetDefaults += ProjectileSetDefaults;
			On_NPC.UpdateNPC_BuffApplyDOTs += ApplyDOTs;
			On_NPC.NPCLoot += NPCLoot;
			On_NPC.NewNPC += NewNPC;
			On_NPC.GetAvailableNPCSlot += GetAvailableNPCSlot;
			On_Projectile.NewProjectile_IEntitySource_float_float_float_float_int_int_float_int_float_float_float += NewProjectile;
			On_Projectile.Kill += KillProjectile;
			On_Item.NewItem_Inner += NewItem;
			On_WorldGen.KillTile += KillTile;
			On_Player.Hurt_PlayerDeathReason_int_int_refHurtInfo_bool_bool_int_bool_float_float_float += PlayerHurt;
			On_Player.KillMe += PlayerKillMe;
			On_CommonCode.DropItemLocalPerClientAndSetNPCMoneyTo0 += DropInstanced;
			On_Player.ItemCheck += ItemCheck;
			On_NPC.CountNPCS += CountNPCS;
			On_NPC.AnyNPCs += AnyNPCs;
		}

		private static void UpdateNPC(On_NPC.orig_UpdateNPC orig, NPC self, int i)
		{
			if (!self.active) {
				orig(self, i);
				return;
			}

			if (SimContext.IsServer) {
				if (ServerSim.TryGetByIndex(i, out _)) {
					self.whoAmI = i;
					return;
				}
				orig(self, i);
				return;
			}

			if (SimContext.IsClient) {
				if (ClientSim.GuardOf(i) != GuardMode.None) {
					self.whoAmI = i;
					return;
				}

				UpdateClientNpc(orig, self, i);
				return;
			}

			orig(self, i);
		}

		private static void UpdateClientNpc(On_NPC.orig_UpdateNPC orig, NPC self, int i)
		{
			if (ClientSim.TryGetSim(self, out var data, out var fight)) {
				if (data.Role == SimRole.Dormant) {
					self.whoAmI = i;
					return;
				}

				ClientSim.BeforeLocalUpdate(fight);
				ClientSim.NeedTiles(fight, self);
				if (!self.noTileCollide) {
					int tileX = (int)(self.Center.X / 16f);
					int tileY = (int)(self.Center.Y / 16f);
					if (!Main.sectionManager.TilesLoaded(tileX - 3, tileY - 3, tileX + 3, tileY + 3)) {
						self.whoAmI = i;
						return;
					}
				}

				ClientPool pool = SimRules.OwnsLife(self) ? ClientSim.PoolOf(fight, self) : null;
				int lifeBefore = self.life;
				bool vulnerableBefore = SimRules.IsVulnerable(self);
				int ownBefore = pool?.Outgoing.Accumulated ?? 0;
				using (SimContext.EnterSim(fight.Id, SubjectKind.NPC, i))
					orig(self, i);
				var updated = SimNPC.Of(self);
				if (updated != null)
					updated.Updated = true;
				if (pool != null)
					ClientSim.CheckDeathSequence(fight, pool, self, lifeBefore, vulnerableBefore, ownBefore);
				return;
			}

			int predicting = ChatHooks.PredictingNpc;
			ChatHooks.PredictingNpc = i;
			try {
				orig(self, i);
			}
			finally {
				ChatHooks.PredictingNpc = predicting;
			}
		}

		private static void UpdateProjectile(On_Projectile.orig_Update orig, Projectile self, int i)
		{
			if (SimContext.IsClient && ClientSim.TryGetSimProjectile(self, out var fight)) {
				using (SimContext.EnterSim(fight.Id, SubjectKind.Projectile, i))
					orig(self, i);
				return;
			}

			orig(self, i);
		}

		private static void ItemCheck(On_Player.orig_ItemCheck orig, Player self)
		{
			bool watch = SimContext.IsClient && self.whoAmI == Main.myPlayer;
			if (watch)
				ActionWatch.Begin(self);
			try {
				orig(self);
			}
			finally {
				if (watch)
					ActionWatch.End();
			}
		}

		private static int CountNPCS(On_NPC.orig_CountNPCS orig, int type)
		{
			if (SimContext.InSim)
				ClientSim.OnNpcsCounted(type);
			return orig(type);
		}

		private static bool AnyNPCs(On_NPC.orig_AnyNPCs orig, int type)
		{
			if (SimContext.InSim)
				ClientSim.OnNpcsCounted(type);
			return orig(type);
		}

		private static int StrikeNPC(On_NPC.orig_StrikeNPC_HitInfo_bool_bool orig, NPC self, NPC.HitInfo hit, bool fromNet, bool noPlayerInteraction)
		{
			if (!SimContext.IsClient)
				return orig(self, hit, fromNet, noPlayerInteraction);

			if (ClientSim.TryGetLiveSim(self, out _, out var fight)) {
				SimFrame caller = SimContext.Top;
				bool callerInSim = SimContext.InSim;
				ClientPool pool = ClientSim.PoolOf(fight, self);
				int ownerIndex = self.realLife >= 0 ? self.realLife : self.whoAmI;
				NPC owner = (uint)ownerIndex < (uint)Main.maxNPCs ? Main.npc[ownerIndex] : self;
				int lifeBefore = owner.life;
				bool vulnerableBefore = SimRules.IsVulnerable(owner);
				bool countable = pool != null && !fromNet && !self.immortal && self.life > 0;
				bool local = !fromNet && IsCausedByLocalPlayer(callerInSim, caller);
				bool debuffKill = ownerIndex == dotOwner;
				bool selfShare = countable && !local && callerInSim && caller.Subject == SubjectKind.Projectile && !hit.InstantKill;
				int participants = Math.Max(1, fight.ServerParticipants);
				if (selfShare && participants > 1)
					hit.Damage = Math.Max(1, (hit.Damage + participants - 1) / participants);

				int dealt;
				using (local ? ClientSim.WatchPools(fight, self, pool) : default)
				using (SimContext.EnterSim(fight.Id, SubjectKind.NPC, self.whoAmI))
					dealt = orig(self, hit, fromNet, noPlayerInteraction);

				if (countable && dealt > 0 && !debuffKill) {
					ClientSim.OnPoolLifeDropped(pool);
					bool deathStarted = SimRules.DeathSequenceStarted(owner, lifeBefore, vulnerableBefore);
					int amount = deathStarted ? Math.Max(0, lifeBefore) : Math.Min(dealt, Math.Max(0, lifeBefore));
					if (local || selfShare)
						pool.Outgoing.Add(amount);
				}
				return dealt;
			}

			if (SimContext.InSim && self.active) {
				return 0;
			}

			return orig(self, hit, fromNet, noPlayerInteraction);
		}

		private static bool IsCausedByLocalPlayer(bool callerInSim, SimFrame caller)
		{
			if (!callerInSim)
				return true;

			if (caller.Subject == SubjectKind.Projectile && (uint)caller.SubjectIndex < (uint)Main.maxProjectiles) {
				Projectile projectile = Main.projectile[caller.SubjectIndex];
				return projectile.active && projectile.friendly && !projectile.hostile && projectile.owner == Main.myPlayer;
			}

			return false;
		}

		private static void CheckDead(On_NPC.orig_checkDead orig, NPC self)
		{
			if (SimContext.IsClient && ClientSim.TryGetSimEntity(self, out var data, out var fight)) {
				if (self.active && self.life <= 0 && SimRules.OwnsLife(self)) {
					data.DeathRuns++;
					ClientSim.OnLocalDeath(fight, self, data);
				}

				using (SimContext.EnterSim(fight.Id, SubjectKind.NPC, self.whoAmI))
					orig(self);
				return;
			}

			orig(self);
		}

		private static void HitEffect(On_NPC.orig_HitEffect_HitInfo orig, NPC self, NPC.HitInfo hit)
		{
			if (SimContext.IsClient && ClientSim.TryGetSimEntity(self, out var data, out var fight)) {
				if (self.life <= 0 && SimRules.OwnsLife(self))
					ClientSim.OnLocalDeath(fight, self, data);

				using (SimContext.EnterSim(fight.Id, SubjectKind.NPC, self.whoAmI))
					orig(self, hit);
				return;
			}

			orig(self, hit);
		}

		private static void Transform(On_NPC.orig_Transform orig, NPC self, int newType)
		{
			if (SimContext.IsClient && ClientSim.TryGetLiveSim(self, out var data, out var fight)) {
				int oldType = self.type;
				using (SimContext.EnterSim(fight.Id, SubjectKind.NPC, self.whoAmI))
					orig(self, newType);

				var after = SimNPC.Of(self);
				if (after != null && after.FightId == 0)
					after.CopyMembership(fight.Id, data.Role, data.PoolKey);
				return;
			}

			orig(self, newType);
		}

		private static void NPCSetDefaults(On_NPC.orig_SetDefaults orig, NPC self, int type, NPCSpawnParams spawnparams)
		{
			if (!SimContext.InSim || !self.active || self.type <= NPCID.None) {
				orig(self, type, spawnparams);
				return;
			}

			var before = SimNPC.Of(self);
			int fightId = before?.FightId ?? 0;
			SimRole role = before?.Role ?? SimRole.None;
			int poolKey = before?.PoolKey ?? PoolKeys.Root;
			orig(self, type, spawnparams);

			if (fightId != SimContext.CurrentFightId || role == SimRole.None || role == SimRole.Dormant)
				return;

			var after = SimNPC.Of(self);
			if (after != null && after.FightId == 0) {
				after.CopyMembership(fightId, role, poolKey);
			}
		}

		private static void ScaleStats(On_NPC.orig_ScaleStats orig, NPC self, int? activePlayersCount, GameModeData gameModeData, float? strengthOverride)
		{
			if (!activePlayersCount.HasValue && SimContext.InSim && ClientSim.TryGet(SimContext.CurrentFightId, out var fight) && fight.ScalePlayers > 1) {
				activePlayersCount = fight.ScalePlayers;
			}

			orig(self, activePlayersCount, gameModeData, strengthOverride);
		}

		private static void ProjectileSetDefaults(On_Projectile.orig_SetDefaults orig, Projectile self, int type)
		{
			if (!SimContext.InSim || !self.active || self.type <= ProjectileID.None || ClientSim.ProjAllocFight != 0) {
				orig(self, type);
				return;
			}

			int fightId = SimProjectile.Of(self)?.FightId ?? 0;
			orig(self, type);

			if (fightId == 0 || fightId != SimContext.CurrentFightId)
				return;

			var after = SimProjectile.Of(self);
			if (after != null && after.FightId == 0) {
				after.FightId = fightId;
			}
		}

		private static void ApplyDOTs(On_NPC.orig_UpdateNPC_BuffApplyDOTs orig, NPC self)
		{
			if (!SimContext.IsClient || !ClientSim.TryGetLiveSim(self, out _, out var fight)) {
				orig(self);
				return;
			}

			ClientPool pool = ClientSim.PoolOf(fight, self);
			using var watch = HasBuffs(self) ? ClientSim.WatchPools(fight, self, pool) : default;
			if (pool == null) {
				orig(self);
				return;
			}

			int ownerIndex = self.realLife >= 0 ? self.realLife : self.whoAmI;
			NPC owner = Main.npc[ownerIndex];
			int lifeBefore = owner.life;
			bool vulnerableBefore = SimRules.IsVulnerable(owner);
			SimNPC ownerData = SimNPC.Of(owner);
			int deathRuns = ownerData?.DeathRuns ?? 0;
			int previousOwner = dotOwner;
			dotOwner = ownerIndex;
			try {
				orig(self);
			}
			finally {
				dotOwner = previousOwner;
			}

			bool deathStarted = SimRules.DeathSequenceStarted(owner, lifeBefore, vulnerableBefore);
			bool died = owner.life <= 0 || !owner.active || (ownerData?.DeathRuns ?? 0) != deathRuns || deathStarted;
			int loss = died ? lifeBefore : lifeBefore - owner.life;
			if (loss > 0 && !owner.immortal) {
				ClientSim.OnPoolLifeDropped(pool);
				pool.Outgoing.Add(Math.Min(loss, Math.Max(0, lifeBefore)));
			}
		}

		private static void RunPartKillHooks(ClientFight fight, NPC npc, SimNPC data)
		{
			if (data.Role == SimRole.Root || data.Role == SimRole.Dormant || SimRules.IsBossLike(npc) || npc.type <= NPCID.None)
				return;

			using (SimContext.EnterSim(fight.Id, SubjectKind.NPC, npc.whoAmI)) {
				if (NPCLoader.PreKill(npc))
					NPCLoader.OnKill(npc);
			}
		}

		private static bool HasBuffs(NPC npc)
		{
			for (int i = 0; i < NPC.maxBuffs; i++) {
				if (npc.buffType[i] > 0 && npc.buffTime[i] > 0)
					return true;
			}
			return false;
		}

		private static void NPCLoot(On_NPC.orig_NPCLoot orig, NPC self)
		{
			if (!SimContext.IsClient) {
				orig(self);
				return;
			}

			bool sim = ClientSim.TryGetSimEntity(self, out var data, out var fight);
			if (sim || SimContext.InSim) {
				if (sim) {
					data.DeathRuns++;
					ClientSim.OnLocalDeath(fight, self, data);
					ClientSim.OnLocalLootPlace(fight, self, data);
					RunPartKillHooks(fight, self, data);
				}
				return;
			}

			orig(self);
		}

		private static int NewNPC(On_NPC.orig_NewNPC orig, IEntitySource source, int x, int y, int type, int start, float ai0, float ai1, float ai2, float ai3, int target)
		{
			if (SimContext.IsServer)
				return ServerSim.OnNewNPC(orig, source, x, y, type, start, ai0, ai1, ai2, ai3, target);

			if (!SimContext.IsClient)
				return orig(source, x, y, type, start, ai0, ai1, ai2, ai3, target);

			int fightId = ClientSim.AttributeNewEntity(source, out _);
			if (fightId <= 0 && SimContext.Top.Kind == FrameKind.View)
				return Main.maxNPCs;
			if (fightId <= 0 || !ClientSim.TryGet(fightId, out var fight))
				return orig(source, x, y, type, start, ai0, ai1, ai2, ai3, target);

			int previous = ClientSim.AllocFight;
			ClientSim.AllocFight = fightId;
			int index;
			try {
				using (SimContext.EnterSim(fightId, SubjectKind.None, -1))
					index = orig(source, x, y, type, start, ai0, ai1, ai2, ai3, target);
			}
			finally {
				ClientSim.AllocFight = previous;
			}

			if ((uint)index < (uint)Main.maxNPCs && Main.npc[index].active && Main.npc[index].type <= NPCID.None) {
				Main.npc[index].active = false;
				return index;
			}

			if ((uint)index < (uint)Main.maxNPCs && Main.npc[index].active) {
				NPC npc = Main.npc[index];
				var data = SimNPC.Of(npc);
				if (data != null && data.FightId == 0)
					data.CopyMembership(fightId, SimRole.Child, PoolKeys.Root);
				if (npc.target >= 0 && npc.target < Main.maxPlayers)
					npc.target = ClientSim.TargetPlayer(fight);

				ClientSim.OnLocalNpcCreated(fight, npc, SimNPC.Of(npc), DyingParent(source));
			}
			return index;
		}

		private static NPC DyingParent(IEntitySource source)
		{
			if (source is not EntitySource_Parent { Entity: NPC parent })
				return null;

			return source is EntitySource_Death || parent.life <= 0 || !parent.active ? parent : null;
		}

		private static int GetAvailableNPCSlot(On_NPC.orig_GetAvailableNPCSlot orig, int type, int startIndex)
		{
			if (SimContext.IsServer) {
				if (IsFromLastEmptySlot(type) && !Main.npc[TopSlot].active)
					return TopSlot;

				if (ServerSim.ReservationActive)
					return FindSlot(type, startIndex, 0, LocalSlots.Start);

				int low = FindFreeSlot(type, startIndex, 0, SimSettings.ReservedSlotStart);
				if (low >= 0)
					return low;
			}
			else if (SimContext.IsClient && ClientSim.AllocFight > 0) {
				return FindSlot(type, startIndex, LocalSlots.Start, TopSlot);
			}

			return orig(type, startIndex);
		}

		private static int TopSlot => Main.maxNPCs - 1;

		private static bool IsFromLastEmptySlot(int type) => type >= 0 && type < NPCID.Sets.SpawnFromLastEmptySlot.Length && NPCID.Sets.SpawnFromLastEmptySlot[type];

		private static int FindFreeSlot(int type, int startIndex, int low, int high)
		{
			int start = Math.Max(startIndex, low);
			if (start >= high)
				return -1;

			bool fromEnd = type >= 0 && type < NPCID.Sets.SpawnFromLastEmptySlot.Length && NPCID.Sets.SpawnFromLastEmptySlot[type];
			if (fromEnd) {
				for (int i = high - 1; i >= start; i--) {
					if (!Main.npc[i].active)
						return i;
				}
			}
			else {
				for (int i = start; i < high; i++) {
					if (!Main.npc[i].active)
						return i;
				}
			}
			return -1;
		}

		private static int FindSlot(int type, int startIndex, int low, int high)
		{
			int start = startIndex;
			if (start >= high) {
				start = low;
			}
			start = Math.Max(start, low);

			bool fromEnd = type >= 0 && type < NPCID.Sets.SpawnFromLastEmptySlot.Length && NPCID.Sets.SpawnFromLastEmptySlot[type];
			for (int pass = 0; pass < 2; pass++) {
				if (fromEnd) {
					for (int i = high - 1; i >= start; i--) {
						if (pass == 0 ? !Main.npc[i].active : Main.npc[i].CanBeReplacedByOtherNPCs)
							return i;
					}
				}
				else {
					for (int i = start; i < high; i++) {
						if (pass == 0 ? !Main.npc[i].active : Main.npc[i].CanBeReplacedByOtherNPCs)
							return i;
					}
				}
			}
			return -1;
		}

		private static int NewProjectile(On_Projectile.orig_NewProjectile_IEntitySource_float_float_float_float_int_int_float_int_float_float_float orig,
			IEntitySource source, float x, float y, float speedX, float speedY, int type, int damage, float knockBack, int owner, float ai0, float ai1, float ai2)
		{
			if (!SimContext.IsClient) {
				int created = orig(source, x, y, speedX, speedY, type, damage, knockBack, owner, ai0, ai1, ai2);
				if (SimContext.IsServer)
					LootDelivery.OnServerProjectile(created, source);
				return created;
			}

			int fightId = ClientSim.AttributeNewEntity(source, out bool explicitlyReal);
			if (explicitlyReal && SimContext.InSim && IsHostileType(type)) {
				fightId = SimContext.CurrentFightId;
				explicitlyReal = false;
			}

			if (fightId > 0 && ClientSim.TryGet(fightId, out var fight)) {
				PlayerIndexFields.OnNewProjectile(fight, type, ref ai0, ref ai1, ref ai2);
				int previous = ClientSim.ProjAllocFight;
				ClientSim.ProjAllocFight = fightId;
				int index;
				try {
					using (SimContext.EnterSim(fightId, SubjectKind.None, -1))
						index = orig(source, x, y, speedX, speedY, type, damage, knockBack, owner, ai0, ai1, ai2);
				}
				finally {
					ClientSim.ProjAllocFight = previous;
				}

				if ((uint)index < (uint)Main.maxProjectiles) {
					var data = SimProjectile.Of(Main.projectile[index]);
					if (data != null && data.FightId == 0)
						data.FightId = fightId;
				}
				return index;
			}

			if (explicitlyReal && SimContext.InSim) {
				using (SimContext.EnterReal())
					return orig(source, x, y, speedX, speedY, type, damage, knockBack, owner, ai0, ai1, ai2);
			}

			return orig(source, x, y, speedX, speedY, type, damage, knockBack, owner, ai0, ai1, ai2);
		}

		private static bool IsHostileType(int type)
			=> ContentSamples.ProjectilesByType.TryGetValue(type, out var sample) && sample.hostile && !sample.friendly;

		private static void KillProjectile(On_Projectile.orig_Kill orig, Projectile self)
		{
			if (SimContext.IsClient && self.active) {
				if (ClientSim.TryGetSimProjectile(self, out var fight)) {
					using (SimContext.EnterSim(fight.Id, SubjectKind.Projectile, self.whoAmI))
						orig(self);
					return;
				}

				if (SimContext.InSim && self.owner == Main.myPlayer) {
					using (SimContext.EnterReal())
						orig(self);
					return;
				}
			}

			orig(self);
		}

		private static int NewItem(On_Item.orig_NewItem_Inner orig, IEntitySource source, int x, int y, int width, int height, Item itemToClone, int type, int stack, bool noBroadcast, int pfix, bool noGrabDelay, bool reverseLookup)
		{
			if (SimContext.IsClient) {
				bool inSim = SimContext.InSim;
				if (LootDelivery.IsLoot(source, inSim)) {
					Item before = Main.item[Main.maxItems];
					int index;
					using (inSim ? SimContext.EnterReal() : default)
						index = orig(source, x, y, width, height, itemToClone, type, stack, noBroadcast, pfix, noGrabDelay, reverseLookup);
					LootDelivery.Capture(before, new Rectangle(x, y, width, height), noGrabDelay);
					return index;
				}

				if (inSim)
					return Main.maxItems;
			}

			return orig(source, x, y, width, height, itemToClone, type, stack, noBroadcast, pfix, noGrabDelay, reverseLookup);
		}

		private static void KillTile(On_WorldGen.orig_KillTile orig, int i, int j, bool fail, bool effectOnly, bool noItem)
		{
			if (SimContext.IsClient && SimContext.InSim) {
				orig(i, j, fail, effectOnly, true);
				return;
			}

			orig(i, j, fail, effectOnly, noItem);
		}

		private static double PlayerHurt(On_Player.orig_Hurt_PlayerDeathReason_int_int_refHurtInfo_bool_bool_int_bool_float_float_float orig, Player self,
			PlayerDeathReason damageSource, int damage, int hitDirection, out Player.HurtInfo info, bool pvp, bool quiet, int cooldownCounter, bool dodgeable,
			float armorPenetration, float scalingArmorPenetration, float knockback)
		{
			if (SimContext.InSim) {
				if (self.whoAmI != Main.myPlayer) {
					info = default;
					return 0.0;
				}

				using (SimContext.EnterReal())
					return orig(self, damageSource, damage, hitDirection, out info, pvp, quiet, cooldownCounter, dodgeable, armorPenetration, scalingArmorPenetration, knockback);
			}

			return orig(self, damageSource, damage, hitDirection, out info, pvp, quiet, cooldownCounter, dodgeable, armorPenetration, scalingArmorPenetration, knockback);
		}

		private static void PlayerKillMe(On_Player.orig_KillMe orig, Player self, PlayerDeathReason damageSource, double dmg, int hitDirection, bool pvp)
		{
			if (SimContext.InSim) {
				if (self.whoAmI == Main.myPlayer) {
					using (SimContext.EnterReal())
						orig(self, damageSource, dmg, hitDirection, pvp);
				}
				return;
			}

			orig(self, damageSource, dmg, hitDirection, pvp);
		}

		private static void DropInstanced(On_CommonCode.orig_DropItemLocalPerClientAndSetNPCMoneyTo0 orig, NPC npc, int itemId, int stack, bool interactionRequired)
		{
			if (SimContext.IsServer && ServerSim.TryDropInstancedPerParticipant(npc, itemId, stack, interactionRequired))
				return;

			orig(npc, itemId, stack, interactionRequired);
		}
	}
}
