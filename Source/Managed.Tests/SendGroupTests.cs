using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Xunit;

namespace ENet.Tests {
	/// <summary>
	/// With a send group, several datagrams for one peer leave with one system call and the shorter ones get zero bytes at
	/// their end. What the receiver hands out must be the same bytes in the same order as without it.
	/// </summary>
	[Collection("ENet")]
	public class SendGroupTests {
		private static bool Linux => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

		private static byte[] Make(int number, int length) {
			byte[] data = new byte[length];
			new Random(number).NextBytes(data);
			BitConverter.TryWriteBytes(data, number);
			data[length - 1] = (byte)(number % 3);
			return data;
		}

		private static void Send(Peer peer, byte channel, byte[] data, PacketFlags flags) {
			Packet packet = default;
			packet.Create(data, data.Length, flags);
			Assert.True(peer.Send(channel, ref packet));
		}

		private static List<byte[]> Collect(LoopbackPair pair, int count, int timeout = 20000) {
			List<byte[]> got = new List<byte[]>();
			pair.PumpUntil(() => got.Count >= count, (host, e) => {
				if (e.Type != EventType.Receive)
					return;

				byte[] data = new byte[e.Packet.Length];
				e.Packet.CopyTo(data);
				got.Add(data);
				e.Packet.Dispose();
			}, timeout);
			return got;
		}

		[Fact]
		public void WithoutAsking_NothingIsGrouped() {
			using LoopbackPair pair = new LoopbackPair();

			for (int i = 0; i < 10; i++)
				Send(pair.ServerToClient, 1, Make(i, 1100), PacketFlags.Unsequenced);

			Assert.Equal(10, Collect(pair, 10).Count);
			Assert.Equal(0u, pair.Server.GroupsSent);
		}

		[Fact]
		public void TheHost_SaysWhatItUses() {
			using LoopbackPair pair = new LoopbackPair();

			Assert.Equal(Linux ? 16u : 1u, pair.Server.SetSendGroup(16));
			Assert.Equal(Linux ? 32u : 1u, pair.Server.SetSendGroup(1000));
			Assert.Equal(1u, pair.Server.SetSendGroup(0));
		}

		[Theory]
		[InlineData(PacketFlags.Unsequenced, 2)]
		[InlineData(PacketFlags.Unsequenced, 16)]
		[InlineData(PacketFlags.None, 16)]
		[InlineData(PacketFlags.Reliable, 16)]
		public void Bursts_OfDifferentLengths_ArriveUnchanged_InOrder(PacketFlags flags, uint group) {
			using LoopbackPair pair = new LoopbackPair();
			pair.Server.SetSendGroup(group);
			Random random = new Random(11);
			List<byte[]> sent = new List<byte[]>(), got = new List<byte[]>();

			for (int burst = 0; burst < 60; burst++) {
				int count = random.Next(1, 24);

				for (int i = 0; i < count; i++) {
					byte[] data = Make(sent.Count, random.Next(4) == 0 ? random.Next(5, 1240) : random.Next(1040, 1150));
					sent.Add(data);
					Send(pair.ServerToClient, 1, data, flags);
				}

				got.AddRange(Collect(pair, count));
			}

			Assert.Equal(sent.Count, got.Count);
			Assert.All(Enumerable.Range(0, sent.Count), i => Assert.Equal(sent[i], got[i]));

			if (Linux)
				Assert.True(pair.Server.GroupsSent >= 30, $"{pair.Server.GroupsSent} groups");
		}

		[Fact]
		public void LongReliablePackets_AndVoice_ArriveThroughLoss() {
			using LoopbackPair pair = new LoopbackPair();
			pair.Server.SetSendGroup(16);
			Random random = new Random(5);
			InterceptCallback lose = (ref Event e, ref Address address, IntPtr data, int length) => random.Next(100) < 15 ? 1 : 0;
			pair.Server.SetInterceptCallback(lose);
			pair.Client.SetInterceptCallback(lose);
			List<byte[]> sent = new List<byte[]>();

			for (int i = 0; i < 40; i++) {
				byte[] data = Make(i, 20000 + i * 37);
				sent.Add(data);
				Send(pair.ServerToClient, 0, data, PacketFlags.Reliable);
				Send(pair.ServerToClient, 1, new byte[] { 255, 255, 255, 127, 9 }, PacketFlags.Unsequenced);
			}

			List<byte[]> got = new List<byte[]>();
			bool all = pair.PumpUntil(() => got.Count >= sent.Count, (host, e) => {
				if (e.Type != EventType.Receive)
					return;

				if (e.Packet.Length > 100) {
					byte[] data = new byte[e.Packet.Length];
					e.Packet.CopyTo(data);
					got.Add(data);
				}

				e.Packet.Dispose();
			}, 60000);
			GC.KeepAlive(lose);

			Assert.True(all, $"{got.Count} of {sent.Count} arrived");
			Assert.All(Enumerable.Range(0, sent.Count), i => Assert.Equal(sent[i], got[i]));
		}

		[Fact]
		public void ADisconnect_BehindABurst_ComesAfterIt() {
			using LoopbackPair pair = new LoopbackPair();
			pair.Server.SetSendGroup(16);

			for (int i = 0; i < 12; i++)
				Send(pair.ServerToClient, 0, Make(i, 1100), PacketFlags.Reliable);

			pair.ServerToClient.DisconnectLater(7);
			int got = 0;
			uint reason = 0;
			pair.PumpUntil(() => reason != 0, (host, e) => {
				if (e.Type == EventType.Receive) {
					got++;
					e.Packet.Dispose();
				} else if (e.Type == EventType.Disconnect && host == pair.Client) {
					reason = e.Data;
				}
			});

			Assert.Equal(12, got);
			Assert.Equal(7u, reason);
		}
	}
}
