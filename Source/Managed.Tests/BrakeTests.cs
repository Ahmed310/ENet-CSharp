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
	public class BrakeTests {
		private const byte Ordinary = 1;
		private const byte Free = 2;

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

			public Line() {
				ushort port = FreePort();
				serverAddress = new IPEndPoint(IPAddress.Loopback, port);
				server.Create(new Address { Port = port }, 2, 2);
				client.Create(1, 2);
				Address address = new Address { Port = (ushort)((IPEndPoint)toClient.LocalEndPoint).Port };
				address.SetIP("127.0.0.1");
				client.Connect(address, 2);
				bool connected = false;
				Pump(5000, () => connected, null, e => { if (e.Type == EventType.Connect) { Player = e.Peer; connected = true; } });
				Assert.True(connected);
			}

			public float Brake() {
				Player.PingInterval(20);
				Player.ConfigureThrottle(300, 2, 8, 0);
				Pump(1500);
				Player.ConfigureThrottle(600000, 0, 4, 0);
				delay = 250;
				Pump(5000, () => Player.PacketsThrottle < 80f);
				Player.ConfigureThrottle(600000, 0, 0, 0);
				Player.PingInterval(60000);
				delay = 1;
				Pump(1500);
				Assert.InRange(Player.PacketsThrottle, 20f, 80f);
				return Player.PacketsThrottle;
			}

			public void Pump(int milliseconds, Func<bool> done = null, Action<byte[], int> received = null, Action<Event> atServer = null) {
				for (long end = clock.ElapsedMilliseconds + milliseconds; clock.ElapsedMilliseconds < end && (done == null || !done());) {
					while (server.Service(0, out Event e) > 0) {
						atServer?.Invoke(e);

						if (e.Type == EventType.Receive)
							e.Packet.Dispose();
					}

					Carry();

					while (client.Service(0, out Event e) > 0) {
						if (e.Type != EventType.Receive)
							continue;

						int length = e.Packet.Length;
						byte[] data = new byte[length];
						e.Packet.CopyTo(data);
						e.Packet.Dispose();
						received?.Invoke(data, length);
					}
				}
			}

			private void Carry() {
				long now = clock.ElapsedMilliseconds;

				while (toClient.Available > 0) {
					clientAddress ??= new IPEndPoint(IPAddress.Any, 0);
					up.Enqueue((now + delay, buffer[..toClient.ReceiveFrom(buffer, ref clientAddress)]));
				}

				while (toServer.Available > 0)
					down.Enqueue((now + delay, buffer[..toServer.Receive(buffer)]));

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

			private static ushort FreePort() {
				using Socket socket = Udp();
				return (ushort)((IPEndPoint)socket.LocalEndPoint).Port;
			}

			public void Dispose() {
				client.Dispose();
				server.Dispose();
				toClient.Dispose();
				toServer.Dispose();
			}
		}

		private static void Send(Peer peer, byte kind, int number, int size, PacketFlags flags) {
			byte[] payload = new byte[size];
			payload[0] = kind;
			BitConverter.TryWriteBytes(payload.AsSpan(1), number);

			for (int i = 5; i < size; i++)
				payload[i] = (byte)(number + i);

			Packet packet = default;
			packet.Create(payload, size, flags);
			Assert.True(peer.Send(0, ref packet));
		}

		private static Dictionary<byte, List<int>> Deliver(Line line, int bursts, Action<int> queueBurst) {
			Dictionary<byte, List<int>> got = new Dictionary<byte, List<int>> { [Ordinary] = new List<int>(), [Free] = new List<int>() };

			void Take(byte[] data, int length) {
				int number = BitConverter.ToInt32(data, 1);

				for (int i = 5; i < length; i++)
					Assert.Equal((byte)(number + i), data[i]);

				got[data[0]].Add(number);
			}

			for (int burst = 0; burst < bursts; burst++) {
				queueBurst(burst);
				line.Pump(3, null, Take);
			}

			line.Pump(300, null, Take);
			return got;
		}

		[Fact]
		public void TheBrakeDropsItsShare_AndNotTheRestOfTheBurst() {
			using Line line = new Line();
			float percent = line.Brake();
			const int bursts = 300, size = 8;

			List<int> got = Deliver(line, bursts, burst => {
				for (int i = 0; i < size; i++)
					Send(line.Player, Ordinary, burst * size + i, 40, PacketFlags.Unsequenced);
			})[Ordinary];

			float arrived = 100f * got.Count / (bursts * size);
			Assert.Equal(percent, line.Player.PacketsThrottle);
			Assert.InRange(arrived, percent - 2f, percent + 6f);
			int afterALoss = Enumerable.Range(1, bursts * size - 1).Count(n => n % size != 0 && !got.Contains(n - 1) && got.Contains(n));
			Assert.True(afterALoss > bursts / 4, $"only {afterALoss} packets arrived right behind a dropped one");
		}

		[Fact]
		public void AnUnthrottledPacketArrives_AlsoRightBehindADroppedOne() {
			using Line line = new Line();
			line.Brake();
			const int bursts = 400;

			Dictionary<byte, List<int>> got = Deliver(line, bursts, burst => {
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

			Dictionary<byte, List<int>> got = Deliver(line, bursts, burst => {
				Send(line.Player, Ordinary, burst, 4000, PacketFlags.UnreliableFragmented);
				Send(line.Player, Free, burst, 60, PacketFlags.Unsequenced | PacketFlags.Unthrottled);
			});

			Assert.InRange(100f * got[Ordinary].Count / bursts, percent - 8f, percent + 8f);
			Assert.Equal(Enumerable.Range(0, bursts), got[Free].OrderBy(n => n));
		}
	}
}
