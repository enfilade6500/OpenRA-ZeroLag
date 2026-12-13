// Does the server's HTTP code recover when the far end goes quiet?
//
// The dedicated server talks HTTPS to the master server (the ping that lists it), to the player database (when
// a registered player joins) and to the map repository, all through OpenRA.Support.HttpClientFactory, which
// shares one connection pool per process. This program stands in for the far end and makes it misbehave in the
// two ways a server can go quiet, then asks whether requests are answered again once it is well:
//
//   silent  it accepts the TCP connection and says nothing (the TLS handshake never finishes), and never closes
//   mute    it completes the handshake, reads the request, and never answers
//
// It has to run on the release's own .NET runtime, because the behaviour under test is the runtime's:
// tools/run-http-probe.sh compiles it in place of OpenRA.Server.dll in a copy of the release directory.
// Exit code 0: recovered from both. 1: requests still unanswered after the far end was well again.
//
// Arguments (all optional): <ping timeout ms, 2000> <pings while quiet, 5> <seconds allowed to recover, 40>
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenRA.Support;

static class HttpProbe
{
	enum FarEnd { Well, Silent, Mute }

	static volatile FarEnd farEnd = FarEnd.Well;
	static int accepted;
	static readonly List<object> HeldOpen = new List<object>();
	static readonly Stopwatch Clock = Stopwatch.StartNew();
	static X509Certificate2 certificate;

	static void Say(string s) { Console.WriteLine($"[{Clock.Elapsed.TotalSeconds,5:F1}s] {s}"); }

	static async Task Serve(Socket socket, bool answer)
	{
		try
		{
			var ssl = new SslStream(new NetworkStream(socket, true));
			await ssl.AuthenticateAsServerAsync(certificate);

			var buffer = new byte[8192];
			var text = new StringBuilder();
			while (!text.ToString().Contains("\r\n\r\npinging"))
			{
				var n = await ssl.ReadAsync(buffer, 0, buffer.Length);
				if (n == 0)
					return;

				text.Append(Encoding.ASCII.GetString(buffer, 0, n));
			}

			if (!answer)
			{
				lock (HeldOpen)
					HeldOpen.Add(ssl);

				return;
			}

			// One request per connection: a server pings every three minutes and idle connections live one
			var reply = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
			await ssl.WriteAsync(reply, 0, reply.Length);
			ssl.Dispose();
		}
		catch { }
	}

	static async Task<bool> Ping(string url, int timeoutMs, Func<string> note = null)
	{
		var watch = Stopwatch.StartNew();
		string result;
		var ok = false;
		try
		{
			var client = HttpClientFactory.Create();
			using (var limit = new CancellationTokenSource(timeoutMs))
			using (var response = await client.PostAsync(url, new StringContent("pinging"), limit.Token))
				await response.Content.ReadAsStringAsync();

			result = $"answered in {watch.ElapsedMilliseconds} ms";
			ok = true;
		}
		catch (OperationCanceledException) when (watch.ElapsedMilliseconds >= timeoutMs - 100)
		{
			result = $"no answer within {timeoutMs} ms";
		}
		catch (Exception e)
		{
			result = $"failed after {watch.ElapsedMilliseconds} ms ({e.GetType().Name}: {e.GetBaseException().Message})";
		}

		Say($"  ping: {result}{note?.Invoke()}");
		return ok;
	}

	static async Task<bool> Recovers(string url, int timeoutMs, int allowSeconds, string after)
	{
		farEnd = FarEnd.Well;
		var since = accepted;
		var start = Clock.Elapsed.TotalSeconds;
		Say($"The far end is well again; the connections it left hanging stay as they are. Up to {allowSeconds}s to recover:");
		var pings = 0;
		while (Clock.Elapsed.TotalSeconds - start < allowSeconds)
		{
			pings++;
			if (await Ping(url, timeoutMs, () => $"; new connections since it was well: {accepted - since}"))
			{
				Say($"RECOVERED from a {after} far end {Clock.Elapsed.TotalSeconds - start:F1}s after it was well again.");
				return true;
			}

			await Task.Delay(1000);
		}

		Say($"WEDGED: {pings} pings in {allowSeconds}s after a {after} far end was well again, none answered, " +
			$"{accepted - since} new connections attempted.");
		return false;
	}

	static async Task<int> Main(string[] args)
	{
		var timeoutMs = args.Length > 0 ? int.Parse(args[0]) : 2000;
		var quietPings = args.Length > 1 ? int.Parse(args[1]) : 5;
		var allowSeconds = args.Length > 2 ? int.Parse(args[2]) : 40;

		var lazy = (Lazy<HttpMessageHandler>)typeof(HttpClientFactory)
			.GetField("Handler", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
		var handler = (SocketsHttpHandler)lazy.Value;

		// The stand-in far end has a self-signed certificate. Accepting it changes nothing about the pool.
		handler.SslOptions.RemoteCertificateValidationCallback = (a, b, c, d) => true;

		var gameVersion = typeof(HttpClientFactory).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
		var zeroLag = "stock";
		foreach (var a in gameVersion)
			if (a.Key == "ZeroLagVersion")
				zeroLag = a.Value;

		var connectLimit = handler.ConnectTimeout == Timeout.InfiniteTimeSpan ? "none" : $"{handler.ConnectTimeout.TotalSeconds:F0}s";
		Say($".NET {Environment.Version}, OpenRA.Game {zeroLag}; time limit on connecting: {connectLimit}; " +
			$"connections per host: {handler.MaxConnectionsPerServer}");

		using (var rsa = RSA.Create(2048))
		{
			var request = new CertificateRequest("CN=http-probe", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			var selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
			certificate = new X509Certificate2(selfSigned.Export(X509ContentType.Pfx));
		}

		var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start(200);
		var url = $"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/ping";
		_ = Task.Run(async () =>
		{
			while (true)
			{
				var socket = await listener.AcceptSocketAsync();
				Interlocked.Increment(ref accepted);
				var state = farEnd;
				if (state == FarEnd.Silent)
					lock (HeldOpen)
						HeldOpen.Add(socket);
				else
					_ = Serve(socket, state == FarEnd.Well);
			}
		});

		Say("The far end is well:");
		for (var i = 0; i < 3; i++)
			if (!await Ping(url, timeoutMs))
			{
				Say("BROKEN: the probe's own far end did not answer.");
				return 2;
			}

		foreach (var quiet in new[] { FarEnd.Silent, FarEnd.Mute })
		{
			var name = quiet == FarEnd.Silent ? "silent" : "mute";
			farEnd = quiet;
			Say(quiet == FarEnd.Silent
				? "The far end goes silent: it accepts connections and says nothing."
				: "The far end goes mute: it takes the request and never answers.");

			var before = accepted;
			for (var i = 0; i < quietPings; i++)
				if (await Ping(url, timeoutMs, () => $"; connections left hanging: {accepted - before}"))
				{
					Say("BROKEN: a ping was answered while the far end was quiet.");
					return 2;
				}

			if (!await Recovers(url, timeoutMs, allowSeconds, name))
				return 1;

			for (var i = 0; i < 2; i++)
				if (!await Ping(url, timeoutMs))
				{
					Say("WEDGED: answered once and then not again.");
					return 1;
				}
		}

		Say("PASS: requests are answered again after both kinds of quiet.");
		return 0;
	}
}
