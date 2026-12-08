using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using CatCore.Models.Twitch.Helix.Responses.Badges;
using CatCore.Models.Twitch.Media;
using CatCore.Services.Twitch.Interfaces;
using Serilog;

namespace CatCore.Services.Twitch.Media
{
	public class TwitchBadgeDataProvider
	{
		/// <summary>
		/// Minimum time between two reloads triggered by a badge that is missing from the cache.
		/// </summary>
		private static readonly TimeSpan MISSING_BADGE_RELOAD_COOLDOWN = TimeSpan.FromMinutes(1);

		private readonly ILogger _logger;
		private readonly ITwitchHelixApiService _twitchHelixApiService;

		private IReadOnlyDictionary<string, TwitchBadge> _globalBadges;
		private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, TwitchBadge>> _channelBadges;
		private readonly ConcurrentDictionary<string, DateTime> _lastMissingBadgeReload;

		public TwitchBadgeDataProvider(ILogger logger, ITwitchHelixApiService twitchHelixApiService)
		{
			_logger = logger;
			_twitchHelixApiService = twitchHelixApiService;

			_globalBadges = new ReadOnlyDictionary<string, TwitchBadge>(new Dictionary<string, TwitchBadge>());
			_channelBadges = new ConcurrentDictionary<string, IReadOnlyDictionary<string, TwitchBadge>>();
			_lastMissingBadgeReload = new ConcurrentDictionary<string, DateTime>();
		}

		internal async Task TryRequestGlobalResources()
		{
			try
			{
				var globalBadges = await _twitchHelixApiService.GetGlobalBadges().ConfigureAwait(false);
				if (globalBadges == null)
				{
					_logger.Warning("Failed to retrieve the global Twitch badges");
					return;
				}

				_globalBadges = ParseBadgeData("TwitchGlobalBadge_", globalBadges.Value.Data);
				_logger.Debug("Finished caching {BadgeCount} global Twitch badges", _globalBadges.Count);
			}
			catch (Exception e)
			{
				_logger.Warning(e, "Failed to retrieve the global Twitch badges");
			}
		}

		internal async Task TryRequestChannelResources(string userId)
		{
			try
			{
				var channelBadges = await _twitchHelixApiService.GetBadgesForChannel(userId).ConfigureAwait(false);
				if (channelBadges == null)
				{
					_logger.Warning("Failed to retrieve the Twitch badges for channel {ChannelId}", userId);
					return;
				}

				var parsedBadges = ParseBadgeData("TwitchChannelBadge_" + userId, channelBadges.Value.Data);
				_channelBadges[userId] = parsedBadges;
				_logger.Debug("Finished caching {BadgeCount} Twitch channel badges for channel {ChannelId}", parsedBadges.Count, userId);
			}
			catch (Exception e)
			{
				_logger.Warning(e, "Failed to retrieve the Twitch badges for channel {ChannelId}", userId);
			}
		}

		internal void ReleaseAllResources()
		{
			_globalBadges = new Dictionary<string, TwitchBadge>();
			_channelBadges.Clear();
		}

		internal void ReleaseChannelResources(string userId)
		{
			_channelBadges.TryRemove(userId, out _);
		}

		private static ReadOnlyDictionary<string, TwitchBadge> ParseBadgeData(string identifierPrefix, List<BadgeData>? badgeData)
		{
			var parsedTwitchBadges = new Dictionary<string, TwitchBadge>();
			if (badgeData == null)
			{
				return new ReadOnlyDictionary<string, TwitchBadge>(parsedTwitchBadges);
			}

			foreach (var badge in badgeData)
			{
				if (badge.Versions == null)
				{
					continue;
				}

				foreach (var badgeVersion in badge.Versions)
				{
					var simpleIdentifier = badge.SetId + "/" + badgeVersion.Id;
					// Indexer instead of Add: a duplicate entry must not throw away the whole badge set.
					parsedTwitchBadges[simpleIdentifier] = new TwitchBadge(identifierPrefix + simpleIdentifier, badge.SetId, badgeVersion.ImageUrl4X);
				}
			}

			return new ReadOnlyDictionary<string, TwitchBadge>(parsedTwitchBadges);
		}

		public bool TryGetBadge(string identifier, string userId, out TwitchBadge? badge)
		{
			if (_channelBadges.TryGetValue(userId, out var channelBadges) && channelBadges.TryGetValue(identifier, out badge))
			{
				return true;
			}

			if (_globalBadges.TryGetValue(identifier, out badge))
			{
				return true;
			}

			// The badge isn't known: either the initial load failed or Twitch added a badge since. Reload in the
			// background (rate limited) so later messages get it, instead of staying badge-less for the whole session.
			ReloadAfterMissingBadge(userId);
			return false;
		}

		private void ReloadAfterMissingBadge(string userId)
		{
			if (string.IsNullOrEmpty(userId))
			{
				return;
			}

			var now = DateTime.UtcNow;
			var last = _lastMissingBadgeReload.GetOrAdd(userId, DateTime.MinValue);
			if (now - last < MISSING_BADGE_RELOAD_COOLDOWN || !_lastMissingBadgeReload.TryUpdate(userId, now, last))
			{
				return;
			}

			_logger.Debug("Unknown Twitch badge in channel {ChannelId}, reloading the badge data", userId);
			_ = Task.Run(() => Task.WhenAll(TryRequestGlobalResources(), TryRequestChannelResources(userId)), CancellationToken.None);
		}
	}
}
