using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace ENet.Tests {
	/// <summary>
	/// When a peer answers late, the library drops a part of its unreliable packets (the packet throttle). It must drop that
	/// part and not more: a dropped packet takes its own fragments with it, never the packets queued behind it.
	/// </summary>
	[Collection("ENet")]
	[FlushPoolCounters]
	public class BrakeTests {
		private const byte Ordinary = 1, Free = 2, End = 3;

		/// <summary>A server and a client with a delay line between them, all on the calling thread.</summary>
		private sealed class Line : IDisposable {
			private readonly Host server = new Host(), client = new Host();
			private readonly Socket toClient = Udp(), toServer = Udp();
			private readonly Queue<(long At, byte[] Data)> down = new Queue<(long, byte[])>(), up = new Queue<(long, byte[])>();
			private readonly Stopwatch clock = Stopwatch.StartNew();
			private readonly byte[] buffer = new byte[2048];
			private readonly IPEndPoint serverAddress;
			private EndPoint clientAddress;
			private int delay = 20;
			public Peer Player;
			public int BigDatagrams;

			public Line() {
				ushort port = Listen(server);
				serverAddress = new IPEndPoint(IPAddress.Loopback, port);
				client.Create(1, 2);
				Address address = new Address { Port = (ushort)((IPEndPoint)toClient.LocalEndPoint).Port };
				address.SetIP("127.0.0.1");
				client.Connect(address, 2);
				bool connected = false;
				Pump(5000, () => connected, null, e => { if (e.Type == EventType.Connect) { Player = e.Peer; connected = true; } });
				Assert.True(connected);
			}

			/// <summary>Late answers pull the brake, then it opens again step by step until it stands at about three quarters and stays there.</summary>
			public float Brake() {
				Player.PingInterval(20);

				for (int attempt = 0; attempt < 5 && !(Player.PacketsThrottle >= 70f && Player.PacketsThrottle <= 90f); attempt++) {
					delay = 20;
					Player.ConfigureThrottle(300, 2, 4, 0);
					Pump(1500);
					Player.ConfigureThrottle(600000, 0, 4, 0);
					delay = 250;
					Pump(3000, () => Player.PacketsThrottle < 70f);
					Player.ConfigureThrottle(600000, 0, 0, 0);
					delay = 1;
					Pump(1000);
					Player.ConfigureThrottle(600000, 1, 0, 0);
					Pump(5000, () => Player.PacketsThrottle >= 70f);
					Player.ConfigureThrottle(600000, 0, 0, 0);
				}

				Player.PingInterval(60000);
				Pump(100);
				Assert.InRange(Player.PacketsThrottle, 70f, 90f);
				BigDatagrams = 0;
				return Player.PacketsThrottle;
			}

			public void Group(uint number) {
				server.SetSendGroup(number);
			}

			public void Flush() {
				server.Flush();
			}

			public void Pump(int milliseconds, Func<bool> done = null, Action<byte[], int> received = null, Action<Event> atServer = null) {
				for (long end = clock.ElapsedMilliseconds + milliseconds; clock.ElapsedMilliseconds < end && (done == null || !done());) {
					int result;

					while ((result = server.Service(0, out Event e)) > 0) {
						atServer?.Invoke(e);

						if (e.Type == EventType.Receive)
							e.Packet.Dispose();
					}

					Assert.True(result == 0, "the server host failed");
					Carry();

					while ((result = client.Service(0, out Event e)) > 0) {
						if (e.Type != EventType.Receive)
							continue;

						int length = e.Packet.Length;
						byte[] data = new byte[length];
						e.Packet.CopyTo(data);
						e.Packet.Dispose();
						received?.Invoke(data, length);
					}

					Assert.True(result == 0, "the client host failed");
				}
			}

			private void Carry() {
				long now = clock.ElapsedMilliseconds;

				while (toClient.Available > 0) {
					clientAddress ??= new IPEndPoint(IPAddress.Any, 0);
					up.Enqueue((now + delay, buffer[..toClient.ReceiveFrom(buffer, ref clientAddress)]));
				}

				while (toServer.Available > 0) {
					int length = toServer.Receive(buffer);
					BigDatagrams += length > 1000 ? 1 : 0;
					down.Enqueue((now + delay, buffer[..length]));
				}

				while (up.Count > 0 && up.Peek().At <= now)
					toServer.SendTo(up.Dequeue().Data, serverAddress);

				while (down.Count > 0 && down.Peek().At <= now)
					toClient.SendTo(down.Dequeue().Data, clientAddress);
			}

			private static Socket Udp() {
				Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 1 << 20 };
				socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
				return socket;
			}

			private static ushort Listen(Host host) {
				for (int attempt = 1; ; attempt++) {
					ushort port;

					using (Socket socket = Udp())
						port = (ushort)((IPEndPoint)socket.LocalEndPoint).Port;

					try {
						host.Create(new Address { Port = port }, 2, 2);
						return port;
					} catch (InvalidOperationException) when (attempt < 5) {
					}
				}
			}

			public void Dispose() {
				client.Dispose();
				server.Dispose();
				toClient.Dispose();
				toServer.Dispose();
			}
		}

		private static void Send(Peer peer, byte kind, int number, int size, PacketFlags flags, byte channel = 0) {
			byte[] payload = new byte[size];
			payload[0] = kind;
			BitConverter.TryWriteBytes(payload.AsSpan(1), number);

			for (int i = 5; i < size; i++)
				payload[i] = (byte)(number + i);

			Packet packet = default;
			packet.Create(payload, size, flags);
			Assert.True(peer.Send(channel, ref packet));
		}

		/// <summary>The throttle drops packets while the next datagram is built. Their free callback may use the host, so it must come later.</summary>
		[Theory]
		[InlineData(1)]
		[InlineData(16)]
		public void TheCallback_OfADroppedPacket_MayFlushTheHost(uint group) {
			using Line line = new Line();
			line.Brake();
			line.Group(group);
			const int bursts = 40, size = 1100;
			int freed = 0;
			PacketFreeCallback callback = packet => {
				freed++;
				line.Flush();
			};

			Dictionary<byte, List<int>> got = Deliver(line, bursts, size, burst => {
				for (int i = 0; i < 8; i++) {
					byte[] payload = new byte[size];
					int number = burst * 8 + i;
					payload[0] = Ordinary;
					BitConverter.TryWriteBytes(payload.AsSpan(1), number);

					for (int k = 5; k < size; k++)
						payload[k] = (byte)(number + k);

					Packet packet = default;
					packet.Create(payload, size, PacketFlags.Unsequenced);
					packet.SetFreeCallback(callback);
					Assert.True(line.Player.Send(0, ref packet));
				}
			});
			GC.KeepAlive(callback);

			Assert.Equal(bursts * 8, freed);
			Assert.InRange(got[Ordinary].Count, bursts * 8 * 6 / 10, bursts * 8 * 95 / 100);
			Assert.Equal(got[Ordinary].Distinct().Count(), got[Ordinary].Count);
		}

		private static Dictionary<byte, List<int>> Deliver(Line line, int bursts, int ordinarySize, Action<int> queueBurst) {
			Dictionary<byte, List<int>> got = new Dictionary<byte, List<int>> { [Ordinary] = new List<int>(), [Free] = new List<int>(), [End] = new List<int>() };

			void Take(byte[] data, int length) {
				Assert.Equal(data[0] == Ordinary ? ordinarySize : length, length);
				int number = BitConverter.ToInt32(data, 1);

				for (int i = 5; i < length; i++)
					Assert.Equal((byte)(number + i), data[i]);

				got[data[0]].Add(number);
			}

			for (int burst = 0; burst < bursts; burst++) {
				queueBurst(burst);
				line.Pump(3, null, Take);
			}

			Send(line.Player, End, 0, 5, PacketFlags.Reliable);
			line.Pump(30000, () => got[End].Count > 0, Take);
			line.Pump(50, null, Take);
			Assert.Single(got[End]);
			return got;
		}

		[Fact]
		public void TheBrakeDropsItsShare_AndNotTheRestOfTheBurst() {
			using Line line = new Line();
			float percent = line.Brake();
			const int bursts = 300, size = 8;

			List<int> got = Deliver(line, bursts, 40, burst => {
				for (int i = 0; i < size; i++)
					Send(line.Player, Ordinary, burst * size + i, 40, PacketFlags.Unsequenced);
			})[Ordinary];

			float arrived = 100f * got.Count / (bursts * size);
			Assert.Equal(percent, line.Player.PacketsThrottle);
			Assert.InRange(arrived, percent - 1f, percent + 5f);
			int afterALoss = Enumerable.Range(1, bursts * size - 1).Count(n => n % size != 0 && !got.Contains(n - 1) && got.Contains(n));
			Assert.True(afterALoss > bursts / 4, $"only {afterALoss} packets arrived right behind a dropped one");
		}

		[Fact]
		public void AnUnthrottledPacketArrives_AlsoRightBehindADroppedOne() {
			using Line line = new Line();
			line.Brake();
			const int bursts = 400;

			Dictionary<byte, List<int>> got = Deliver(line, bursts, 40, burst => {
				Send(line.Player, Ordinary, burst, 40, PacketFlags.Unsequenced);
				Send(line.Player, Free, burst, 200, PacketFlags.Unsequenced | PacketFlags.Unthrottled);
			});

			Assert.True(got[Ordinary].Count < bursts, "the brake must have dropped something");
			Assert.Equal(Enumerable.Range(0, bursts), got[Free].OrderBy(n => n));
		}

		[Fact]
		public void AFragmentedPacketIsDroppedAsAWhole_AndTheNextOneIsNot() {
			using Line line = new Line();
			float percent = line.Brake();
			const int bursts = 300;

			// Both carry the same pair of sequence numbers, the big one on channel 0 and the small one on channel 1.
			Dictionary<byte, List<int>> got = Deliver(line, bursts, 4000, burst => {
				Send(line.Player, Ordinary, burst, 4000, PacketFlags.UnreliableFragmented);
				Send(line.Player, Free, burst, 60, PacketFlags.Unthrottled, 1);
			});

			Assert.InRange(100f * got[Ordinary].Count / bursts, percent - 1f, percent + 5f);
			Assert.Equal(Enumerable.Range(0, bursts), got[Free]);
			Assert.Equal(got[Ordinary].Count * 3, line.BigDatagrams);
		}
	}
}
