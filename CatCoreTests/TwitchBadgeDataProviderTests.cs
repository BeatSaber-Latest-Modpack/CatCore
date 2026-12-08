using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CatCore.Models.Twitch.Helix.Responses;
using CatCore.Models.Twitch.Helix.Responses.Badges;
using CatCore.Services.Twitch.Interfaces;
using CatCore.Services.Twitch.Media;
using FluentAssertions;
using Serilog;
using Xunit;

namespace CatCoreTests
{
	public class TwitchBadgeDataProviderTests
	{
		private const string CHANNEL_ID = "27092176";

		[Fact]
		public async Task CachedGlobalAndChannelBadgesAreFound()
		{
			var helix = FakeHelix.Create(
				global: Response(Badge("broadcaster", "1"), Badge("moderator", "1")),
				channel: Response(Badge("subscriber", "0")));
			var provider = new TwitchBadgeDataProvider(new LoggerConfiguration().CreateLogger(), helix);

			await provider.TryRequestGlobalResources();
			await provider.TryRequestChannelResources(CHANNEL_ID);

			provider.TryGetBadge("broadcaster/1", CHANNEL_ID, out var broadcaster).Should().BeTrue();
			broadcaster!.Uri.Should().Be("https://img/broadcaster/1");
			provider.TryGetBadge("subscriber/0", CHANNEL_ID, out _).Should().BeTrue();
		}

		[Fact]
		public async Task DuplicateBadgeEntriesDoNotDropTheWholeBadgeSet()
		{
			var helix = FakeHelix.Create(global: Response(Badge("broadcaster", "1"), Badge("broadcaster", "1"), Badge("turbo", "1")));
			var provider = new TwitchBadgeDataProvider(new LoggerConfiguration().CreateLogger(), helix);

			await provider.TryRequestGlobalResources();

			provider.TryGetBadge("turbo/1", CHANNEL_ID, out _).Should().BeTrue();
		}

		[Fact]
		public async Task FailedLoadIsRetriedWhenAnUnknownBadgeIsSeen()
		{
			// Regression: when the initial badge load failed, every message stayed badge-less for the whole session.
			var fake = new FakeHelixState { Global = null };
			var helix = FakeHelix.Create(fake);
			var provider = new TwitchBadgeDataProvider(new LoggerConfiguration().CreateLogger(), helix);

			await provider.TryRequestGlobalResources();
			fake.Global = Response(Badge("broadcaster", "1"));

			// First message after the failed load: not known yet, triggers a background reload.
			provider.TryGetBadge("broadcaster/1", CHANNEL_ID, out _).Should().BeFalse();

			var deadline = DateTime.UtcNow.AddSeconds(5);
			while (!provider.TryGetBadge("broadcaster/1", CHANNEL_ID, out _) && DateTime.UtcNow < deadline)
			{
				await Task.Delay(20);
			}

			provider.TryGetBadge("broadcaster/1", CHANNEL_ID, out _).Should().BeTrue();

			// Another unknown badge within the cooldown must not hit the API again.
			provider.TryGetBadge("unknown/1", CHANNEL_ID, out _).Should().BeFalse();
			await Task.Delay(100);
			fake.GlobalCalls.Should().Be(2, "the reload is rate limited to one per cooldown period");
		}

		private static BadgeData Badge(string setId, string versionId)
			=> new(setId, new List<BadgeVersion> { new(versionId, "", "", $"https://img/{setId}/{versionId}") });

		private static ResponseBase<BadgeData> Response(params BadgeData[] badges) => new(new List<BadgeData>(badges));

		public sealed class FakeHelixState
		{
			public ResponseBase<BadgeData>? Global;
			public ResponseBase<BadgeData>? Channel;
			public int GlobalCalls;
		}

		public class FakeHelix : DispatchProxy
		{
			private FakeHelixState _state = null!;

			public static ITwitchHelixApiService Create(ResponseBase<BadgeData>? global = null, ResponseBase<BadgeData>? channel = null)
				=> Create(new FakeHelixState { Global = global, Channel = channel });

			public static ITwitchHelixApiService Create(FakeHelixState state)
			{
				var proxy = DispatchProxy.Create<ITwitchHelixApiService, FakeHelix>();
				((FakeHelix) (object) proxy)._state = state;
				return proxy;
			}

			protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
			{
				switch (targetMethod?.Name)
				{
					case nameof(ITwitchHelixApiService.GetGlobalBadges):
						Interlocked.Increment(ref _state.GlobalCalls);
						return Task.FromResult(_state.Global);
					case nameof(ITwitchHelixApiService.GetBadgesForChannel):
						return Task.FromResult(_state.Channel);
					default:
						throw new NotSupportedException(targetMethod?.Name);
				}
			}
		}
	}
}
