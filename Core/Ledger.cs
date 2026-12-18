using System;
using System.Collections.Generic;

namespace LocalBossSim.Core
{
	public enum LedgerResult
	{
		Applied,
		UnknownClient,
		NonPositive,
		Duplicate,
	}

	public sealed class ServerLedger
	{
		private struct Account
		{
			public long Acked;
			public int LastSeq;
		}

		private readonly Dictionary<int, Account> accounts = new();

		public long TotalDamage { get; private set; }
		public int LifeMax { get; private set; }

		public ServerLedger(int lifeMax)
		{
			LifeMax = Math.Max(1, lifeMax);
		}

		public long Remaining => Math.Max(0, LifeMax - TotalDamage);
		public bool Depleted => TotalDamage >= LifeMax;

		public void ResetAccount(int client) => accounts[client] = default;

		public void ResetAccount(int client, long currentLife)
		{
			long missing = Math.Max(0, LifeMax - Math.Clamp(currentLife, 0, LifeMax));
			accounts[client] = new Account { Acked = Math.Clamp(TotalDamage - missing, 0, TotalDamage) };
		}

		public void RemoveAccount(int client) => accounts.Remove(client);

		public bool HasAccount(int client) => accounts.ContainsKey(client);

		public long AckFor(int client) => accounts.TryGetValue(client, out var a) ? a.Acked : 0;

		public void SetLifeMax(int lifeMax) => LifeMax = Math.Max(1, lifeMax);

		public LedgerResult ApplyReport(int client, int seq, int amount)
		{
			if (!accounts.TryGetValue(client, out var account))
				return LedgerResult.UnknownClient;

			if (amount <= 0)
				return LedgerResult.NonPositive;

			if (seq <= account.LastSeq)
				return LedgerResult.Duplicate;

			account.LastSeq = seq;
			account.Acked += amount;
			accounts[client] = account;
			TotalDamage += amount;
			return LedgerResult.Applied;
		}
	}

	public sealed class RemoteDamageTracker
	{
		public long Pending { get; private set; }

		private long knownUnits;
		private long lastTotal;
		private long lastAck;
		private double carry;

		public void OnPoolUpdate(long totalDamage, long ackForMe, double localPerUnit = 1.0)
		{
			lastTotal = Math.Max(lastTotal, totalDamage);
			lastAck = Math.Max(lastAck, ackForMe);

			long remote = Math.Max(0, lastTotal - lastAck);
			long freshUnits = remote - knownUnits;
			if (freshUnits <= 0)
				return;

			knownUnits = remote;
			double local = freshUnits * (localPerUnit > 0 ? localPerUnit : 1.0) + carry;
			long whole = (long)Math.Floor(local + 1e-9);
			carry = Math.Max(0, local - whole);
			if (whole > 0)
				Pending += whole;
		}

		public long Take(bool vulnerable, long maxAmount)
		{
			if (!vulnerable || Pending <= 0 || maxAmount <= 0)
				return 0;

			long amount = Math.Min(Pending, maxAmount);
			Pending -= amount;
			return amount;
		}

		public long TakeForLife(long life, bool vulnerable)
		{
			if (!vulnerable || life <= 0)
				return 0;

			long cap = life == 1 ? 1 : life - 1;
			return Take(vulnerable: true, cap);
		}
	}

	public static class PoolUnits
	{
		public static double LocalPerUnit(long localLifeMax, long poolLifeMax)
			=> localLifeMax > 0 && poolLifeMax > 0 ? (double)localLifeMax / poolLifeMax : 1.0;

		public static long ToUnits(long localAmount, double localPerUnit, ref double carry)
		{
			if (localAmount <= 0)
				return 0;

			double units = localAmount / (localPerUnit > 0 ? localPerUnit : 1.0) + carry;
			long whole = (long)Math.Floor(units + 1e-9);
			carry = Math.Max(0, units - whole);
			return whole;
		}

		public static long LifeInUnits(long life, long lifeMax, long poolLifeMax)
			=> lifeMax > 0 && poolLifeMax > 0 ? (long)Math.Round((double)life * poolLifeMax / lifeMax) : life;
	}

	public static class PoolKeys
	{
		public const int Root = 0;

		public const int MaxPoolsPerFight = 256;

		private const int TypeBits = 20;
		private const int TypeMask = (1 << TypeBits) - 1;
		public const int MaxOrdinal = (1 << (31 - TypeBits)) - 1;

		public static bool CanMake(int type, int ordinal) => type > 0 && type <= TypeMask && ordinal >= 0 && ordinal <= MaxOrdinal;

		public static int Make(int type, int ordinal) => (ordinal << TypeBits) | (type & TypeMask);

		public static int TypeOf(int key) => key & TypeMask;
	}

	public enum OutcomeDecision
	{
		None,
		Victory,
		Despawn,
	}

	public sealed class OutcomeTracker
	{
		public int ConfirmTicks = 5;
		public int DeathWindowTicks = 60;
		public int StuckDyingTicks = 1800;
		public int MaxDyingTicks = 18000;

		private const int FreshDeathTicks = 300;

		public bool AnyDeath { get; private set; }
		public uint LastDeathTick { get; private set; }

		private bool zero;
		private uint zeroSince;
		private bool dyingOnly;
		private uint dyingOnlySince;
		private uint dyingActivity;

		public void Reset()
		{
			AnyDeath = false;
			LastDeathTick = 0;
			zero = false;
			zeroSince = 0;
			dyingOnly = false;
			dyingOnlySince = 0;
			dyingActivity = 0;
		}

		public void OnDeath(uint tick)
		{
			AnyDeath = true;
			LastDeathTick = tick;
		}

		public OutcomeDecision Update(uint tick, int alive, int dying, bool dyingActive = false)
		{
			if (alive > 0) {
				zero = false;
				dyingOnly = false;
				return OutcomeDecision.None;
			}

			if (dying > 0) {
				zero = false;
				if (!dyingOnly) {
					dyingOnly = true;
					dyingOnlySince = tick;
					dyingActivity = tick;
				}
				if (dyingActive)
					dyingActivity = tick;

				bool stuck = tick - dyingActivity >= (uint)StuckDyingTicks || tick - dyingOnlySince >= (uint)MaxDyingTicks;
				return FreshDeath && stuck ? OutcomeDecision.Victory : OutcomeDecision.None;
			}

			if (dyingOnly) {
				dyingOnly = false;
				if (FreshDeath)
					OnDeath(tick);
			}

			if (!zero) {
				zero = true;
				zeroSince = tick;
			}

			if (tick - zeroSince < (uint)ConfirmTicks)
				return OutcomeDecision.None;

			bool recentDeath = AnyDeath && (long)zeroSince - LastDeathTick <= DeathWindowTicks;
			return recentDeath ? OutcomeDecision.Victory : OutcomeDecision.Despawn;
		}

		private bool FreshDeath => AnyDeath && (long)dyingOnlySince - LastDeathTick <= FreshDeathTicks;
	}

	public sealed class InstantDespawnTracker
	{
		private const int Threshold = 3;

		private readonly Dictionary<int, int> streaks = new();
		private readonly HashSet<int> fallback = new();

		public bool IsFallback(int type) => fallback.Contains(type);

		public void OnFightEnded(int type, bool instantDespawn)
		{
			if (!instantDespawn) {
				streaks.Remove(type);
				return;
			}

			int streak = (streaks.TryGetValue(type, out int previous) ? previous : 0) + 1;
			streaks[type] = streak;
			if (streak >= Threshold)
				fallback.Add(type);
		}

		public void Clear()
		{
			streaks.Clear();
			fallback.Clear();
		}
	}

	public sealed class OutgoingDamage
	{
		public int Accumulated { get; private set; }
		public int LastSeq { get; private set; }

		public void Add(int amount)
		{
			if (amount > 0)
				Accumulated = (int)Math.Min((long)Accumulated + amount, int.MaxValue);
		}

		public bool TryFlush(out int seq, out int amount)
		{
			if (Accumulated <= 0) {
				seq = LastSeq;
				amount = 0;
				return false;
			}

			amount = Accumulated;
			Accumulated = 0;
			seq = ++LastSeq;
			return true;
		}
	}
}
