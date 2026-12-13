#region Copyright & License Information
/*
 * Copyright (c) The OpenRA Developers and Contributors
 * This file is part of OpenRA, which is free software. It is made
 * available to you under the terms of the GNU General Public License
 * as published by the Free Software Foundation, either version 3 of
 * the License, or (at your option) any later version. For more
 * information, see COPYING.
 */
#endregion

using System;
using System.Net.Http;

namespace OpenRA.Support
{
	public static class HttpClientFactory
	{
#if NET5_0_OR_GREATER
		const int MaxConnectionPerServer = 20;
		static readonly TimeSpan ConnectionLifeTime = TimeSpan.FromMinutes(1);

		// ZeroLag: the longest a connection may take to be set up (TCP and the TLS handshake). The runtime's
		// default is no limit, and its pool does not open a second connection to a host while one is being set
		// up for the only request waiting. So one connection that the far end accepted and then never answered
		// and never closed held up every later request to that host until the process was restarted: a server
		// whose ping to the master server met one stayed out of the server list, timing out once a minute.
		// netcode-tests/http-probe shows it.
		static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
#endif

		static readonly Lazy<HttpMessageHandler> Handler = new(GetHandler);

		public static HttpClient Create()
		{
			return new HttpClient(Handler.Value, false);
		}

		static HttpMessageHandler GetHandler()
		{
#if NET5_0_OR_GREATER
			return new SocketsHttpHandler
			{
				// https://github.com/dotnet/corefx/issues/26895
				// https://github.com/dotnet/corefx/issues/26331
				// https://github.com/dotnet/corefx/pull/26839
				PooledConnectionLifetime = ConnectionLifeTime,
				PooledConnectionIdleTimeout = ConnectionLifeTime,
				MaxConnectionsPerServer = MaxConnectionPerServer,
				ConnectTimeout = ConnectTimeout
			};
#else
			return new HttpClientHandler();
#endif
		}
	}
}
