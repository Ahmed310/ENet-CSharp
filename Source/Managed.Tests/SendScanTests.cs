using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Xunit;

namespace ENet.Tests {
	/// <summary>
	/// The library walks its peers only when something was queued or a millisecond passed, and only up to the highest peer in
	/// use. Everything a walk used to do by the way must still happen: resends, acknowledgements, pings, timeouts, new peers.
	/// </summary>
	[Collection("ENet")]
	public class SendScanTests {
		[Fact]
		public void ReliablePackets_AllArriveInOrder_ThroughLossAndAFullWindow() {
			using LoopbackPair pair = new LoopbackPair();
			Random random = new Random(7);
			InterceptCallback lose = (ref Event e, ref Address address, IntPtr data, int length) => random.Next(100) < 15 ? 1 : 0;
			pair.Server.SetInterceptCallback(lose);
			pair.Client.SetInterceptCallback(lose);
			const int count = 1500;
			byte[] payload = new byte[1000];

			for (int i = 0; i < count; i++) {
				BitConverter.TryWriteBytes(payload, i);
				Packet packet = default;
				packet.Create(payload, payload.Length, PacketFlags.Reliable);
				Assert.True(pair.ClientToServer.Send(0, ref packet));
			}

			List<int> got = new List<int>();
			byte[] buffer = new byte[1000];
			bool all = pair.PumpUntil(() => got.Count >= count, (host, e) => {
				if (e.Type != EventType.Receive)
					return;

				e.Packet.CopyTo(buffer);
				got.Add(BitConverter.ToInt32(buffer));
				e.Packet.Dispose();
			}, 60000);
			GC.KeepAlive(lose);

			Assert.True(all, $"{got.Count} of {count} arrived");
			Assert.Equal(Enumerable.Range(0, count), got);
		}

		[Fact]
		public void AQuietConnection_StaysAlive_AndADeadOneTimesOut() {
			using LoopbackPair pair = new LoopbackPair();
			pair.ServerToClient.Timeout(4, 300, 800);
			pair.ClientToServer.Timeout(4, 300, 800);
			pair.ServerToClient.PingInterval(100);
			pair.ClientToServer.PingInterval(100);
			bool lost = false;

			pair.PumpFor(2500, (host, e) => lost |= e.Type == EventType.Timeout || e.Type == EventType.Disconnect);
			Assert.False(lost, "pings must keep a quiet connection");

			Stopwatch dead = Stopwatch.StartNew();
			while (!lost && dead.ElapsedMilliseconds < 10000)
				LoopbackPair.DrainHost(pair.Server, (host, e) => lost |= e.Type == EventType.Timeout);

			Assert.True(lost, "a client that stopped answering must time out");
			Assert.InRange(dead.ElapsedMilliseconds, 200, 5000);
		}

		[Fact]
		public void PeersComeAndGo_AndEveryoneStillGetsItsPacket() {
			using Host server = new Host();
			server.Create(new Address { Port = 27990 }, 512, 2);
			Address address = new Address { Port = 27990 };
			address.SetIP("127.0.0.1");
			Dictionary<int, (Host Host, int Got)> clients = new Dictionary<int, (Host, int)>();
			Dictionary<int, Peer> peers = new Dictionary<int, Peer>();
			Random random = new Random(11);
			int next = 1;

			void Pump(Func<bool> done, string what) {
				Stopwatch time = Stopwatch.StartNew();
				while (!done()) {
					Assert.True(time.ElapsedMilliseconds < 20000, what);
					while (server.Service(0, out Event e) > 0) {
						if (e.Type == EventType.Connect)
							peers[(int)e.Data] = e.Peer;
						else if (e.Type == EventType.Disconnect || e.Type == EventType.Timeout)
							foreach (int key in peers.Where(p => p.Value.ID == e.Peer.ID).Select(p => p.Key).ToArray())
								peers.Remove(key);
						else if (e.Type == EventType.Receive)
							e.Packet.Dispose();
					}
					foreach (int key in clients.Keys.ToArray())
						while (clients[key].Host.Service(0, out Event e) > 0)
							if (e.Type == EventType.Receive) {
								e.Packet.Dispose();
								clients[key] = (clients[key].Host, clients[key].Got + 1);
							}
				}
			}

			try {
				for (int round = 0; round < 8; round++) {
					for (int i = 0; i < 20; i++) {
						Host host = new Host();
						host.Create(1, 2);
						host.Connect(address, 2, (uint)next);
						clients[next++] = (host, 0);
					}
					Pump(() => peers.Count == clients.Count && clients.Keys.All(peers.ContainsKey), $"round {round}: {peers.Count} of {clients.Count} connected");

					foreach (int key in clients.Keys.ToArray())
						clients[key] = (clients[key].Host, 0);
					foreach (Peer peer in peers.Values) {
						Packet packet = default;
						packet.Create(new byte[60], 60, PacketFlags.Reliable);
						Assert.True(peer.Send(0, ref packet));
					}
					Pump(() => clients.Values.All(c => c.Got == 1), $"round {round}: {clients.Values.Count(c => c.Got == 1)} of {clients.Count} got theirs");

					foreach (int key in clients.Keys.OrderBy(_ => random.Next()).Take(round % 2 == 0 ? 15 : clients.Count - 1).ToArray()) {
						peers[key].Disconnect(0);
						Host leaving = clients[key].Host;
						Pump(() => !peers.ContainsKey(key), $"round {round}: {key} did not leave");
						clients.Remove(key);
						leaving.Dispose();
					}
				}
			} finally {
				foreach ((Host host, _) in clients.Values)
					host.Dispose();
			}
		}
	}
}
