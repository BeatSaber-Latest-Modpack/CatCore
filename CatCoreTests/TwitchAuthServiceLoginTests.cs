using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CatCore;
using CatCore.Models.Credentials;
using CatCore.Services.Interfaces;
using CatCore.Services.Twitch;
using FluentAssertions;
using Serilog;
using Xunit;

namespace CatCoreTests
{
	/// <summary>
	/// Tests for the first-time login flow (authorization code exchange) of the Twitch auth service.
	/// </summary>
	public sealed class TwitchAuthServiceLoginTests : IDisposable
	{
		private const string ACCESS_TOKEN = "fresh-access-token";
		private const string REFRESH_TOKEN = "fresh-refresh-token";

		private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "CatCoreTests-" + Guid.NewGuid().ToString("N"));

		public void Dispose()
		{
			if (Directory.Exists(_dataPath))
			{
				Directory.Delete(_dataPath, true);
			}
		}

		[Fact]
		public async Task ExchangingAnAuthorizationCodeStoresTheCredentialsAndAuthenticates()
		{
			// Regression: the new credentials used to be validated before being stored, so the stale-result guard in
			// ValidateAccessTokenCore discarded them and a fresh login never stuck.
			var authService = CreateAuthService(validationScopes: null);

			await authService.GetTokensByAuthorizationCode("auth-code", "http://localhost/callback");

			authService.AccessToken.Should().Be(ACCESS_TOKEN);
			authService.HasTokens.Should().BeTrue();
			authService.Status.Should().Be(AuthenticationStatus.Authenticated);
			authService.FetchLoggedInUserInfo().Should().NotBeNull();
		}

		[Fact]
		public async Task ExchangingAnAuthorizationCodeWhoseTokenFailsValidationLeavesNoCredentials()
		{
			var authService = CreateAuthService(validationScopes: null, validationStatus: HttpStatusCode.Unauthorized);

			await authService.GetTokensByAuthorizationCode("auth-code", "http://localhost/callback");

			authService.HasTokens.Should().BeFalse();
			authService.Status.Should().Be(AuthenticationStatus.Unauthorized);
		}

		private TwitchAuthService CreateAuthService(string[]? validationScopes, HttpStatusCode validationStatus = HttpStatusCode.OK)
		{
			var logger = new LoggerConfiguration().CreateLogger();
			var authService = new TwitchAuthService(logger, new TestKittenPathProvider(_dataPath), new TestConstants(), new Version(2, 0, 0));

			validationScopes ??= (string[]) typeof(TwitchAuthService)
				.GetField("_twitchAuthorizationScope", BindingFlags.NonPublic | BindingFlags.Instance)!
				.GetValue(authService)!;

			var handler = new FakeTwitchHandler(validationScopes, validationStatus);
			ReplaceHttpClient(authService, "_catCoreAuthClient", new HttpClient(handler) { BaseAddress = new Uri("https://localhost/auth/") });
			ReplaceHttpClient(authService, "_twitchAuthClient", new HttpClient(handler) { BaseAddress = new Uri("https://id.twitch.tv/oauth2/") });

			return authService;
		}

		private static void ReplaceHttpClient(TwitchAuthService authService, string fieldName, HttpClient client)
		{
			typeof(TwitchAuthService).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(authService, client);
		}

		private sealed class FakeTwitchHandler : HttpMessageHandler
		{
			private readonly string[] _validationScopes;
			private readonly HttpStatusCode _validationStatus;

			public FakeTwitchHandler(string[] validationScopes, HttpStatusCode validationStatus)
			{
				_validationScopes = validationScopes;
				_validationStatus = validationStatus;
			}

			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				var path = request.RequestUri!.AbsolutePath;
				if (path.EndsWith("/api/twitch/authorize", StringComparison.Ordinal))
				{
					return Task.FromResult(Json(HttpStatusCode.OK, new
					{
						access_token = ACCESS_TOKEN,
						refresh_token = REFRESH_TOKEN,
						token_type = "bearer",
						expires_in = 14400,
						scope = _validationScopes
					}));
				}

				if (path.EndsWith("/validate", StringComparison.Ordinal))
				{
					if (_validationStatus != HttpStatusCode.OK)
					{
						return Task.FromResult(new HttpResponseMessage(_validationStatus));
					}

					request.Headers.Authorization?.Parameter.Should().Be(ACCESS_TOKEN);
					return Task.FromResult(Json(HttpStatusCode.OK, new
					{
						client_id = "test-client-id",
						login = "tester",
						user_id = "1234",
						scopes = _validationScopes,
						expires_in = 14400
					}));
				}

				return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
			}

			private static HttpResponseMessage Json(HttpStatusCode statusCode, object body)
			{
				return new HttpResponseMessage(statusCode)
				{
					Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
				};
			}
		}

		private sealed class TestKittenPathProvider : IKittenPathProvider
		{
			public TestKittenPathProvider(string dataPath)
			{
				DataPath = dataPath;
			}

			public string DataPath { get; }
		}

		private sealed class TestConstants : ConstantsBase
		{
			internal override string TwitchClientId => "test-client-id";

			internal override string CatCoreAuthServerUri => "https://localhost/auth/";
		}
	}
}
