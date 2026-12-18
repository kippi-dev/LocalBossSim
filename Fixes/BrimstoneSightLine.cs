using System.Reflection;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria.ModLoader;

namespace LocalBossSim.Fixes
{
	public class BrimstoneSightLine : ModSystem
	{
		public override void Load()
		{
			if (!ModLoader.TryGetMod("InfernumMode", out Mod infernum))
				return;

			MethodInfo preDraw = infernum.Code?.GetType("InfernumMode.Content.BehaviorOverrides.BossAIs.BrimstoneElemental.BrimstoneElementalBehaviorOverride")
				?.GetMethod("PreDraw", BindingFlags.Public | BindingFlags.Instance);
			if (preDraw != null)
				MonoModHooks.Modify(preDraw, ReverseSightLine);
		}

		private static void ReverseSightLine(ILContext il)
		{
			var cursor = new ILCursor(il);
			if (!cursor.TryGotoNext(MoveType.After, i => i.MatchLdstr("laserAngle")) || !cursor.TryGotoNext(i => i.MatchLdcR4(MathHelper.Pi)) || !cursor.TryGotoNext(i => i.MatchSub()))
				return;

			cursor.Next.OpCode = OpCodes.Call;
			cursor.Next.Operand = il.Import(typeof(BrimstoneSightLine).GetMethod(nameof(SightLineAngle)));
		}

		public static float SightLineAngle(float pi, float angle) => FixesConfig.Enabled ? -angle : pi - angle;
	}
}
