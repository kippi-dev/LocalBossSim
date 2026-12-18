using System;
using System.Reflection;
using LocalBossSim.Core;
using Terraria;
using Terraria.ModLoader;

namespace LocalBossSim.Hooks
{
	internal static class LoaderHooks
	{
		private delegate void OnHitByItemOrig(NPC npc, Player player, Item item, in NPC.HitInfo hit, int damageDone);
		private delegate void OnHitByItemHook(OnHitByItemOrig orig, NPC npc, Player player, Item item, in NPC.HitInfo hit, int damageDone);

		private delegate void OnHitByProjectileOrig(NPC npc, Projectile projectile, in NPC.HitInfo hit, int damageDone);
		private delegate void OnHitByProjectileHook(OnHitByProjectileOrig orig, NPC npc, Projectile projectile, in NPC.HitInfo hit, int damageDone);

		private delegate void ModifyHitByItemOrig(NPC npc, Player player, Item item, ref NPC.HitModifiers modifiers);
		private delegate void ModifyHitByItemHook(ModifyHitByItemOrig orig, NPC npc, Player player, Item item, ref NPC.HitModifiers modifiers);

		private delegate void ModifyHitByProjectileOrig(NPC npc, Projectile projectile, ref NPC.HitModifiers modifiers);
		private delegate void ModifyHitByProjectileHook(ModifyHitByProjectileOrig orig, NPC npc, Projectile projectile, ref NPC.HitModifiers modifiers);

		private delegate void ModifyIncomingHitOrig(NPC npc, ref NPC.HitModifiers modifiers);
		private delegate void ModifyIncomingHitHook(ModifyIncomingHitOrig orig, NPC npc, ref NPC.HitModifiers modifiers);

		private delegate bool NPCCanHitPlayerOrig(NPC npc, Player target, ref int cooldownSlot);
		private delegate bool NPCCanHitPlayerHook(NPCCanHitPlayerOrig orig, NPC npc, Player target, ref int cooldownSlot);

		private delegate void NPCModifyHitPlayerOrig(NPC npc, Player target, ref Player.HurtModifiers modifiers);
		private delegate void NPCModifyHitPlayerHook(NPCModifyHitPlayerOrig orig, NPC npc, Player target, ref Player.HurtModifiers modifiers);

		private delegate void NPCOnHitPlayerOrig(NPC npc, Player target, Player.HurtInfo hurtInfo);
		private delegate void NPCOnHitPlayerHook(NPCOnHitPlayerOrig orig, NPC npc, Player target, Player.HurtInfo hurtInfo);

		private delegate bool ProjCanHitPlayerOrig(Projectile projectile, Player target);
		private delegate bool ProjCanHitPlayerHook(ProjCanHitPlayerOrig orig, Projectile projectile, Player target);

		private delegate void ProjModifyHitPlayerOrig(Projectile projectile, Player target, ref Player.HurtModifiers modifiers);
		private delegate void ProjModifyHitPlayerHook(ProjModifyHitPlayerOrig orig, Projectile projectile, Player target, ref Player.HurtModifiers modifiers);

		private delegate void ProjOnHitPlayerOrig(Projectile projectile, Player target, in Player.HurtInfo hurtInfo);
		private delegate void ProjOnHitPlayerHook(ProjOnHitPlayerOrig orig, Projectile projectile, Player target, in Player.HurtInfo hurtInfo);

		public static void Register()
		{
			Type npcLoader = typeof(NPCLoader);
			Type projectileLoader = typeof(ProjectileLoader);
			Type hitInfoRef = typeof(NPC.HitInfo).MakeByRefType();
			Type hitModifiersRef = typeof(NPC.HitModifiers).MakeByRefType();
			Type hurtModifiersRef = typeof(Player.HurtModifiers).MakeByRefType();
			Type hurtInfoRef = typeof(Player.HurtInfo).MakeByRefType();

			Add(npcLoader, "OnHitByItem", new[] { typeof(NPC), typeof(Player), typeof(Item), hitInfoRef, typeof(int) }, (OnHitByItemHook)OnHitByItem);
			Add(npcLoader, "OnHitByProjectile", new[] { typeof(NPC), typeof(Projectile), hitInfoRef, typeof(int) }, (OnHitByProjectileHook)OnHitByProjectile);
			Add(npcLoader, "ModifyHitByItem", new[] { typeof(NPC), typeof(Player), typeof(Item), hitModifiersRef }, (ModifyHitByItemHook)ModifyHitByItem);
			Add(npcLoader, "ModifyHitByProjectile", new[] { typeof(NPC), typeof(Projectile), hitModifiersRef }, (ModifyHitByProjectileHook)ModifyHitByProjectile);
			Add(npcLoader, "ModifyIncomingHit", new[] { typeof(NPC), hitModifiersRef }, (ModifyIncomingHitHook)ModifyIncomingHit);
			Add(npcLoader, "CanHitPlayer", new[] { typeof(NPC), typeof(Player), typeof(int).MakeByRefType() }, (NPCCanHitPlayerHook)NPCCanHitPlayer);
			Add(npcLoader, "ModifyHitPlayer", new[] { typeof(NPC), typeof(Player), hurtModifiersRef }, (NPCModifyHitPlayerHook)NPCModifyHitPlayer);
			Add(npcLoader, "OnHitPlayer", new[] { typeof(NPC), typeof(Player), typeof(Player.HurtInfo) }, (NPCOnHitPlayerHook)NPCOnHitPlayer);
			Add(projectileLoader, "CanHitPlayer", new[] { typeof(Projectile), typeof(Player) }, (ProjCanHitPlayerHook)ProjCanHitPlayer);
			Add(projectileLoader, "ModifyHitPlayer", new[] { typeof(Projectile), typeof(Player), hurtModifiersRef }, (ProjModifyHitPlayerHook)ProjModifyHitPlayer);
			Add(projectileLoader, "OnHitPlayer", new[] { typeof(Projectile), typeof(Player), hurtInfoRef }, (ProjOnHitPlayerHook)ProjOnHitPlayer);
		}

		private static void Add(Type owner, string name, Type[] parameters, Delegate hook)
		{
			MethodInfo method = owner.GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, parameters, null)
				?? throw new InvalidOperationException($"{owner.Name}.{name}: method not found with the expected signature");
			MonoModHooks.Add(method, hook);
		}

		private static SimContext.Scope EnterFor(NPC npc)
		{
			return SimContext.IsClient && ClientSim.TryGetLiveSim(npc, out _, out var fight)
				? SimContext.EnterSim(fight.Id, SubjectKind.NPC, npc.whoAmI)
				: default;
		}

		private static SimContext.Scope EnterFor(Projectile projectile)
		{
			return SimContext.IsClient && ClientSim.TryGetSimProjectile(projectile, out var fight)
				? SimContext.EnterSim(fight.Id, SubjectKind.Projectile, projectile.whoAmI)
				: default;
		}

		private static PoolWatch WatchLocalHit(NPC npc, bool byLocalPlayer)
			=> SimContext.IsClient && byLocalPlayer && ClientSim.TryGetLiveSim(npc, out _, out var fight)
				? ClientSim.WatchPools(fight, npc, null)
				: default;

		private static void OnHitByItem(OnHitByItemOrig orig, NPC npc, Player player, Item item, in NPC.HitInfo hit, int damageDone)
		{
			using (WatchLocalHit(npc, player != null && player.whoAmI == Main.myPlayer))
			using (EnterFor(npc))
				orig(npc, player, item, in hit, damageDone);
		}

		private static void OnHitByProjectile(OnHitByProjectileOrig orig, NPC npc, Projectile projectile, in NPC.HitInfo hit, int damageDone)
		{
			bool local = projectile != null && projectile.friendly && !projectile.hostile && projectile.owner == Main.myPlayer && !ClientSim.TryGetSimProjectile(projectile, out _);
			using (WatchLocalHit(npc, local))
			using (EnterFor(npc))
				orig(npc, projectile, in hit, damageDone);
		}

		private static void ModifyHitByItem(ModifyHitByItemOrig orig, NPC npc, Player player, Item item, ref NPC.HitModifiers modifiers)
		{
			using (EnterFor(npc))
				orig(npc, player, item, ref modifiers);
		}

		private static void ModifyHitByProjectile(ModifyHitByProjectileOrig orig, NPC npc, Projectile projectile, ref NPC.HitModifiers modifiers)
		{
			using (EnterFor(npc))
				orig(npc, projectile, ref modifiers);
		}

		private static void ModifyIncomingHit(ModifyIncomingHitOrig orig, NPC npc, ref NPC.HitModifiers modifiers)
		{
			if (SimContext.IsClient)
				ClientSim.OnIncomingHitHooks(npc);

			using (EnterFor(npc))
				orig(npc, ref modifiers);
		}

		private static bool NPCCanHitPlayer(NPCCanHitPlayerOrig orig, NPC npc, Player target, ref int cooldownSlot)
		{
			using (EnterFor(npc))
				return orig(npc, target, ref cooldownSlot);
		}

		private static void NPCModifyHitPlayer(NPCModifyHitPlayerOrig orig, NPC npc, Player target, ref Player.HurtModifiers modifiers)
		{
			using (EnterFor(npc))
				orig(npc, target, ref modifiers);
		}

		private static void NPCOnHitPlayer(NPCOnHitPlayerOrig orig, NPC npc, Player target, Player.HurtInfo hurtInfo)
		{
			using (EnterFor(npc))
				orig(npc, target, hurtInfo);
		}

		private static bool ProjCanHitPlayer(ProjCanHitPlayerOrig orig, Projectile projectile, Player target)
		{
			using (EnterFor(projectile))
				return orig(projectile, target);
		}

		private static void ProjModifyHitPlayer(ProjModifyHitPlayerOrig orig, Projectile projectile, Player target, ref Player.HurtModifiers modifiers)
		{
			using (EnterFor(projectile))
				orig(projectile, target, ref modifiers);
		}

		private static void ProjOnHitPlayer(ProjOnHitPlayerOrig orig, Projectile projectile, Player target, in Player.HurtInfo hurtInfo)
		{
			using (EnterFor(projectile))
				orig(projectile, target, in hurtInfo);
		}
	}
}
