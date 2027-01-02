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

		/// <summary>Set by the run with a small loopback MTU: there the system refuses every group and the datagrams must arrive one by one.</summary>
		private static bool SmallPath => Environment.GetEnvironmentVariable("ENET_SMALL_PATH") == "1";

		private static void ExpectGroups(Host server, uint atLeast) {
			if (SmallPath)
				Assert.Equal(0u, server.GroupsSent);
			else if (Linux)
				Assert.True(server.GroupsSent >= atLeast, $"{server.GroupsSent} groups");
		}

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

			ExpectGroups(pair.Server, 30);
			Assert.Equal(0u, pair.Server.PacketsUnsent);
		}

		[Fact]
		public void LongReliablePackets_AndVoice_ArriveThroughLoss() {
			using LoopbackPair pair = new LoopbackPair();
			pair.Server.SetSendGroup(16);
			Random random = new Random(5);
			InterceptCallback lose = (ref Event e, ref Address address, IntPtr data, int length) => random.Next(100) < 15 ? 1 : 0;
			pair.Server.SetInterceptCallback(lose);
			pair.Client.SetInterceptCallback(lose);
			List<byte[]> sent = new List<byte[]>(), got = new List<byte[]>(), voice = new List<byte[]>();
			List<int> heard = new List<int>();

			void Take(Host host, Event e) {
				if (e.Type != EventType.Receive)
					return;

				byte[] data = new byte[e.Packet.Length];
				e.Packet.CopyTo(data);
				e.Packet.Dispose();

				if (e.ChannelID == 0) {
					got.Add(data);
				} else {
					int number = BitConverter.ToInt32(data);
					Assert.Equal(voice[number], data);
					heard.Add(number);
				}
			}

			for (int i = 0; i < 40; i++) {
				sent.Add(Make(i, 20000 + i * 37));
				Send(pair.ServerToClient, 0, sent[i], PacketFlags.Reliable);

				for (int k = 0; k < 5; k++) {
					voice.Add(Make(voice.Count, 1100 + k));
					Send(pair.ServerToClient, 1, voice[voice.Count - 1], PacketFlags.Unsequenced | PacketFlags.Unthrottled);
				}

				pair.PumpUntil(() => false, Take, 5);
			}

			bool all = pair.PumpUntil(() => got.Count >= sent.Count, Take, 60000);
			GC.KeepAlive(lose);

			Assert.True(all, $"{got.Count} of {sent.Count} arrived");
			Assert.All(Enumerable.Range(0, sent.Count), i => Assert.Equal(sent[i], got[i]));
			Assert.InRange(heard.Count, voice.Count * 6 / 10, voice.Count);
			Assert.Equal(heard.OrderBy(n => n), heard);
			ExpectGroups(pair.Server, 10);
		}

		/// <summary>Packets are freed while the server walks over its peers, and the callback may use the server: here it flushes, or ends the connection.</summary>
		[Theory]
		[InlineData(false)]
		[InlineData(true)]
		public void ACallback_InTheMiddleOfABurst_SendsNothingToAnotherPeer(bool disconnect) {
			using LoopbackPair pair = new LoopbackPair();
			using Host other = new Host();
			other.Create(1, 2);
			Address address = new Address { Port = pair.ServerPort };
			address.SetIP("127.0.0.1");
			other.Connect(address, 2);
			Peer second = default;
			bool connected = false;
			List<int> first = new List<int>(), got = new List<int>();

			void Pump(Func<bool> until, int timeout) {
				pair.PumpUntil(() => {
					while (other.Service(0, out Event e) > 0 || other.CheckEvents(out e) > 0) {
						if (e.Type == EventType.Connect) {
							connected = true;
						} else if (e.Type == EventType.Receive) {
							byte[] data = new byte[e.Packet.Length];
							e.Packet.CopyTo(data);
							e.Packet.Dispose();
							Assert.Equal(Make(got.Count, 1100 + got.Count), data);
							got.Add(got.Count);
						}
					}

					return until();
				}, (host, e) => {
					if (e.Type == EventType.Connect && host == pair.Server)
						second = e.Peer;
					else if (e.Type == EventType.Receive)
						first.Add(e.Packet.Length);
					else if (e.Type != EventType.Connect && e.Peer.ID != second.ID)
						first.Add(-1);

					if (e.Type == EventType.Receive)
						e.Packet.Dispose();
				}, timeout);
			}

			Pump(() => connected && second.IsSet, 5000);
			Assert.True(second.IsSet);
			pair.Server.SetSendGroup(16);
			int called = 0;
			ulong before = pair.ServerToClient.BytesSent;
			PacketFreeCallback callback = packet => {
				if (++called != 3)
					return;

				if (disconnect)
					second.DisconnectNow(5);
				else
					pair.Server.Flush();
			};

			for (int i = 0; i < 12; i++) {
				Packet packet = default;
				byte[] data = Make(i, 1100 + i);
				packet.Create(data, data.Length, PacketFlags.Unsequenced);
				packet.SetFreeCallback(callback);
				Assert.True(second.Send(1, ref packet));
			}

			pair.Server.Flush();
			Assert.InRange(pair.ServerToClient.BytesSent - before, 0ul, 200ul); // an acknowledgement or a ping, never a packet of the burst
			Pump(() => got.Count >= 12, disconnect ? 500 : 5000);
			GC.KeepAlive(callback);

			if (!disconnect) // a client that is told to go at once forgets what it has not read yet
				Assert.Equal(12, got.Count);

			Assert.Equal(12, called);
			Assert.Empty(first);
			Assert.Equal(PeerState.Connected, pair.ServerToClient.State);
			ExpectGroups(pair.Server, 1);
		}

		[Fact]
		public void ADisconnect_BehindABurst_ComesAfterIt() {
			using LoopbackPair pair = new LoopbackPair();
			pair.Server.SetSendGroup(16);

			for (int i = 0; i < 12; i++)
				Send(pair.ServerToClient, 0, Make(i, 1100), PacketFlags.Reliable);

			pair.Server.Flush();
			ExpectGroups(pair.Server, 1);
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
