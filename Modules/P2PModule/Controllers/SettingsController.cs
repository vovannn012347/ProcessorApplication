using Common.Interfaces;
using Common.Models;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

using P2PModule.Configuration;
using P2PModule.Controllers.ViewModels;
using P2PModule.Services.Maintenance;

using ProcessorApplication;
using ProcessorApplication.Attributes;
using ProcessorApplication.Configuration.Settings;
using ProcessorApplication.Utils;


namespace P2PModule.Controllers;

/// <summary>
/// Exposes manual actions to modular administrators to override node ratings and close connections.
/// </summary>
[ModuleRoute("P2P")]
[Route("/[area]/[controller]/[action]/{id?}")]
[AdminAccess]
[ApiExplorerSettings(IgnoreApi = true)]
public class SettingsController : Controller
{
    public string ModuleId => P2PModuleEntryPoint.MODULE_ID;

    private readonly ISettingService _settingsService;
    private readonly IOptionsMonitor<P2PSettings> _generalSettings;
    private readonly IOptionsMonitor<StorageSettings> _storageSettings;
    private readonly IOptionsMonitor<GossipSettings> _gossipSandbox;
    private readonly IOptionsMonitor<RatingSettings> _ratingService;
    private readonly IEnumerable<IEndpointProvider> _endpointProviders;
    private readonly AdvertisedCapabilitiesRegistry _capabilities;
    private readonly IConsensusChannelRegistry _channelRegistry;

    public SettingsController(
        ISettingService settingsService,
        IEnumerable<IEndpointProvider> endpointProviders,
        AdvertisedCapabilitiesRegistry capabilities,
        IConsensusChannelRegistry channelRegistry,
        IOptionsMonitor<P2PSettings> general,
        IOptionsMonitor<StorageSettings> python,
        IOptionsMonitor<GossipSettings> none,
        IOptionsMonitor<RatingSettings> osSandbox)
    {
        _settingsService = settingsService;
        _endpointProviders = endpointProviders;
        _capabilities = capabilities;
        _channelRegistry = channelRegistry;
        _generalSettings = general;
        _storageSettings = python;
        _gossipSandbox = none;
        _ratingService = osSandbox;
    }

    public IActionResult Index()
    {
        var model = new P2PSettingsViewModel
        {
            General = _generalSettings.CurrentValue,
            Storage = _storageSettings.CurrentValue,
            Gossip = _gossipSandbox.CurrentValue,
            Rating = _ratingService.CurrentValue
        };
        PopulateLookups(model);

        if (Request.IsAjaxRequest())
        {
            return PartialView(model);
        }

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveP2P(P2PSettingsViewModel model)
    {
        if (model == null)
        {
            ModelState.AddModelError(string.Empty, "Invalid configuration data block supplied.");
            return PartialView("Index", model);
        }

        // Lookups aren't posted back; without this the returned view looped over a null
        // AvailableRoles after every save.
        PopulateLookups(model);

        ModelState.Remove(nameof(model.EndpointProvisions));
        ModelState.Remove(nameof(model.AvailableRoles));
        ModelState.Remove(nameof(model.InstalledConsensusChannels));
        ModelState.Remove(nameof(model.UnavailableConsensusChannels));

        // Isolated validation orchestration
        ValidateGeneral(model.General);
        ValidateStorage(model.Storage);
        ValidateGossip(model.Gossip);
        ValidateRating(model.Rating);

        if (!ModelState.IsValid)
        {
            return PartialView("Index", model);
        }

        try
        {
            _settingsService.SetAutoUpdate(false);
            // Segmented conditional persistence execution 
            await ProcessSaveGeneral(model.General);
            await ProcessSaveStorage(model.Storage);
            await ProcessSaveGossip(model.Gossip);
            await ProcessSaveRating(model.Rating);

            _settingsService.SetAutoUpdate(true);
            _settingsService.ForceUpdateOptionsMonitor();

            TempData["SuccessMessage"] = "P2P network module execution matrix bounds committed successfully.";
        }
        catch (Exception ex)
        {
            ModelState.AddModelError(string.Empty, $"Critical architecture disk commit failure: {ex.Message}");
        }

        return PartialView("Index", model);
    }


    [HttpGet]
    public IActionResult ResolveDiscoveryEndpoint(string actionKey)
    {
        if (string.IsNullOrEmpty(actionKey))
            return Json(new { endpoint = string.Empty });

        // Safely queries our cached providers list
        var handlingProvider = _endpointProviders.FirstOrDefault(p =>
            p.GetEndpointSources().Contains(actionKey, StringComparer.OrdinalIgnoreCase));

        if (handlingProvider != null)
        {
            var endpoints = handlingProvider.ProvideEndpoints(actionKey);
            var targetedEndpoint = endpoints.FirstOrDefault();

            if (!string.IsNullOrEmpty(targetedEndpoint))
            {
                return Json(new { endpoint = targetedEndpoint });
            }
        }

        return Json(new { endpoint = string.Empty });
    }

    #region Validation Subroutines

    private void ValidateGeneral(P2PSettings model)
    {
        if (model == null)
        {
            ModelState.AddModelError(string.Empty, "General network identity settings segment cannot be empty.");
            return;
        }

        if (string.IsNullOrWhiteSpace(model.DataStoragePath))
        {
            ModelState.AddModelError($"General.{nameof(model.DataStoragePath)}", "Data storage directory path is required.");
        }

        if (model.TargetOutboundConnections < 1 || model.TargetOutboundConnections > 50)
        {
            ModelState.AddModelError($"General.{nameof(model.TargetOutboundConnections)}", "Target outbound connections must settle between 1 and 50 paths.");
        }

        if (model.StartupDelaySeconds < 0 || model.StartupDelaySeconds > 300)
        {
            ModelState.AddModelError($"General.{nameof(model.StartupDelaySeconds)}", "Startup initialization delay bounds are constrained between 0 and 300 seconds.");
        }

        if (model.ActiveNodeSecondsBackupPeriod < 60 || model.ActiveNodeSecondsBackupPeriod > 86400)
        {
            ModelState.AddModelError($"General.{nameof(model.ActiveNodeSecondsBackupPeriod)}", "Backup synchronization window period must span between 60 seconds and 24 hours.");
        }

        if (model.TopologyMaintenannceIntervalMs < 5000)
        {
            ModelState.AddModelError($"General.{nameof(model.TopologyMaintenannceIntervalMs)}", "Topology maintenance evaluation loop thread delay cannot drop below 5000ms.");
        }

        if (model.HttpTimeoutSeconds < 1 || model.HttpTimeoutSeconds > 300)
            ModelState.AddModelError($"General.{nameof(model.HttpTimeoutSeconds)}", "HTTP API Timeout is restricted between 1 and 300 seconds.");

        if (model.DefaultHandshakeTimeoutSeconds < 1 || model.DefaultHandshakeTimeoutSeconds > 300)
            ModelState.AddModelError($"General.{nameof(model.DefaultHandshakeTimeoutSeconds)}", "Default Handshake Timeout is restricted between 1 and 300 seconds.");

        if (model.DefaultRequestTimeoutSeconds < 1 || model.DefaultRequestTimeoutSeconds > 120)
            ModelState.AddModelError($"General.{nameof(model.DefaultRequestTimeoutSeconds)}", "Default Request Timeout is restricted between 1 and 120 seconds.");
    }

    private void ValidateStorage(StorageSettings model)
    {
        if (model == null)
        {
            ModelState.AddModelError(string.Empty, "Persistence configuration section properties cannot be empty.");
            return;
        }

        if (model.PersistTimePeriodSeconds < 5)
        {
            ModelState.AddModelError($"Storage.{nameof(model.PersistTimePeriodSeconds)}", "Persistent physical write cycle interval cannot drop below a 5-second floor.");
        }

        if (model.RetainedHistoryEpochsCount < 1)
        {
            ModelState.AddModelError($"Storage.{nameof(model.RetainedHistoryEpochsCount)}", "Retained core chronological ledger epochs count floor boundary must evaluate to at least 1.");
        }
    }

    private void ValidateGossip(GossipSettings model)
    {
        if (model == null)
        {
            ModelState.AddModelError(string.Empty, "Gossip discovery parameters section cannot be empty.");
            return;
        }

        if (model.MaxNewNodesDrip < 1)
        {
            ModelState.AddModelError($"Gossip.{nameof(model.MaxNewNodesDrip)}", "Anti-Dos ingress queue limit metric requires at least 1 node tracking target capacity.");
        }

        if (model.FanoutTargetCount < 1 || model.FanoutTargetCount > 20)
        {
            ModelState.AddModelError($"Gossip.{nameof(model.FanoutTargetCount)}", "Epidemic state relay distribution fanout is bounded between 1 and 20 target endpoints.");
        }
    }

    private void ValidateRating(RatingSettings model)
    {
        if (model == null)
        {
            ModelState.AddModelError(string.Empty, "Trust assessment coefficients matrix section cannot be empty.");
            return;
        }

        if (model.UncertaintyWeight <= 0)
            ModelState.AddModelError($"Rating.{nameof(model.UncertaintyWeight)}", "The uncertainty weight W must be above 0.");
        if (model.PositiveEvidenceLogScale < 0)
            ModelState.AddModelError($"Rating.{nameof(model.PositiveEvidenceLogScale)}", "The damping k must be 0 (off) or above.");
        if (model.ProbationThreshold < -100 || model.ProbationThreshold > 100)
            ModelState.AddModelError($"Rating.{nameof(model.ProbationThreshold)}", "The probation line must be between -100 and 100.");
        if (model.ProbationAttemptsPer10 <= 0)
            ModelState.AddModelError($"Rating.{nameof(model.ProbationAttemptsPer10)}", "Attempts per 10 points must be above 0.");
        if (model.TrustChainMaxHops < 1 || model.TrustChainMaxHops > 6)
            ModelState.AddModelError($"Rating.{nameof(model.TrustChainMaxHops)}", "Trust chain hops must be between 1 and 6.");
        if (model.PositiveDecayPerDay < 0 || model.NegativeDecayPerDay < 0 || model.TrapdoorDecayPerDay < 0)
            ModelState.AddModelError(string.Empty, "Decay rates cannot be negative.");
    }

    #endregion

    /// <summary>Fills the read-only lists the view needs (never posted back by the form).</summary>
    private void PopulateLookups(P2PSettingsViewModel model)
    {
        model.EndpointProvisions = _endpointProviders
            .SelectMany(p => p.GetEndpointSources())
            .Distinct()
            .ToList();
        model.AvailableRoles = _capabilities.All;

        var installed = _channelRegistry.AllChannelIds.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToList();
        model.InstalledConsensusChannels = installed;
        model.UnavailableConsensusChannels = (_generalSettings.CurrentValue.AdvertisedConsensusChannels ?? new List<string>())
            .Where(id => !installed.Contains(id, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// What to store for AdvertisedConsensusChannels: the ticked installed channels, plus any
    /// opted-in channel whose module isn't loaded right now (it can't be shown as a checkbox, so a
    /// save must not silently drop it). The registry intersects this with what's installed.
    /// </summary>
    private List<string> MergeAdvertisedChannels(IEnumerable<string>? posted)
    {
        var installed = _channelRegistry.AllChannelIds;
        var chosen = (posted ?? Enumerable.Empty<string>())
            .Where(id => installed.Contains(id, StringComparer.OrdinalIgnoreCase));
        var keptForAbsentModules = (_generalSettings.CurrentValue.AdvertisedConsensusChannels ?? new List<string>())
            .Where(id => !installed.Contains(id, StringComparer.OrdinalIgnoreCase));

        return chosen.Concat(keptForAbsentModules)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    #region Persistence Subroutines

    private async Task ProcessSaveGeneral(P2PSettings model)
    {
        if (model == null) return;
        var endpoints = model.Endpoints.FirstOrDefault() ?? string.Empty;
        model.Endpoints = endpoints.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .ToList();
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.Endpoints)}", model.Endpoints);
        
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.NodeRoles)}", model.NodeRoles);

        model.AdvertisedConsensusChannels = MergeAdvertisedChannels(model.AdvertisedConsensusChannels);
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.AdvertisedConsensusChannels)}", model.AdvertisedConsensusChannels);
        // Persist temporary tracker flag state
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.IsTemporarilyPromotedTracker)}", model.IsTemporarilyPromotedTracker);

        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.DataStoragePath)}", model.DataStoragePath);
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.StartupDelaySeconds)}", model.StartupDelaySeconds);
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.TargetOutboundConnections)}", model.TargetOutboundConnections);

        var trackers = model.SeedEndpoints.FirstOrDefault() ?? string.Empty;
        model.SeedEndpoints = trackers.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .ToList();
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.SeedEndpoints)}", model.SeedEndpoints);

        var stun = model.StunServers.FirstOrDefault() ?? string.Empty;
        model.StunServers = stun.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .ToList();
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.StunServers)}", model.StunServers);

        //await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.StunServers)}", model.StunServers);
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.KeepAlivePeriodMs)}", model.KeepAlivePeriodMs);
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.ActiveNodeSecondsBackupPeriod)}", model.ActiveNodeSecondsBackupPeriod);
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.TopologyMaintenannceIntervalMs)}", model.TopologyMaintenannceIntervalMs);
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.HttpTimeoutSeconds)}", model.HttpTimeoutSeconds);
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.DefaultHandshakeTimeoutSeconds)}", model.DefaultHandshakeTimeoutSeconds);
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.MaxRelayInactivitySeconds)}", model.MaxRelayInactivitySeconds);
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.DefaultRequestTimeoutSeconds)}", model.DefaultRequestTimeoutSeconds);
        await _settingsService.SetAsync(ModuleId, $"{nameof(P2PSettings)}:{nameof(model.TimeSyncIntervalSeconds)}", model.TimeSyncIntervalSeconds);
    }

    private async Task ProcessSaveStorage(StorageSettings model)
    {
        if (model == null) return;
        await _settingsService.SetAsync(ModuleId, $"{nameof(StorageSettings)}:{nameof(model.PersistTimePeriodSeconds)}", model.PersistTimePeriodSeconds);
        await _settingsService.SetAsync(ModuleId, $"{nameof(StorageSettings)}:{nameof(model.MaxNewNodesDrip)}", model.MaxNewNodesDrip);
        await _settingsService.SetAsync(ModuleId, $"{nameof(StorageSettings)}:{nameof(model.RetainedHistoryEpochsCount)}", model.RetainedHistoryEpochsCount);
        await _settingsService.SetAsync(ModuleId, $"{nameof(StorageSettings)}:{nameof(model.RetainedNodeHistoryEpochs)}", model.RetainedNodeHistoryEpochs);
    }

    private async Task ProcessSaveGossip(GossipSettings model)
    {
        if (model == null) return;
        await _settingsService.SetAsync(ModuleId, $"{nameof(GossipSettings)}:{nameof(model.MaxNewNodesDrip)}", model.MaxNewNodesDrip);
        await _settingsService.SetAsync(ModuleId, $"{nameof(GossipSettings)}:{nameof(model.NodeDripPenalty)}", model.NodeDripPenalty);
        await _settingsService.SetAsync(ModuleId, $"{nameof(GossipSettings)}:{nameof(model.GossipNodesSeconds)}", model.GossipNodesSeconds);
        await _settingsService.SetAsync(ModuleId, $"{nameof(GossipSettings)}:{nameof(model.FanoutTargetCount)}", model.FanoutTargetCount);
        await _settingsService.SetAsync(ModuleId, $"{nameof(GossipSettings)}:{nameof(model.GossipInBatches)}", model.GossipInBatches);
        await _settingsService.SetAsync(ModuleId, $"{nameof(GossipSettings)}:{nameof(model.GossipStaleAgeMs)}", model.GossipStaleAgeMs);
        await _settingsService.SetAsync(ModuleId, $"{nameof(GossipSettings)}:{nameof(model.SeenReportCacheTtlMinutes)}", model.SeenReportCacheTtlMinutes);
    }

    private async Task ProcessSaveRating(RatingSettings model)
    {
        if (model == null) return;
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.UncertaintyWeight)}", model.UncertaintyWeight);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.PositiveEvidenceLogScale)}", model.PositiveEvidenceLogScale);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.TrapdoorWeight)}", model.TrapdoorWeight);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.BadDeltaWeight)}", model.BadDeltaWeight);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.ChallengeFailedWeight)}", model.ChallengeFailedWeight);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.WithholdWeight)}", model.WithholdWeight);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.UnprovenAccusationWeight)}", model.UnprovenAccusationWeight);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.AccuserStake)}", model.AccuserStake);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.PositiveDecayPerDay)}", model.PositiveDecayPerDay);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.NegativeDecayPerDay)}", model.NegativeDecayPerDay);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.TrapdoorDecayPerDay)}", model.TrapdoorDecayPerDay);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.ReportMaxAgeDays)}", model.ReportMaxAgeDays);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.PositiveEvidenceCooldownMinutes)}", model.PositiveEvidenceCooldownMinutes);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.ProbationThreshold)}", model.ProbationThreshold);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.ProbationAttemptsPer10)}", model.ProbationAttemptsPer10);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.ProbationMinIntervalSeconds)}", model.ProbationMinIntervalSeconds);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.ProbationResetMinutes)}", model.ProbationResetMinutes);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.TrustChainMaxHops)}", model.TrustChainMaxHops);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.ReportExchangeMinutes)}", model.ReportExchangeMinutes);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.ExtraStartBasePrice)}", model.ExtraStartBasePrice);
        await _settingsService.SetAsync(ModuleId, $"{nameof(RatingSettings)}:{nameof(model.KeepFullJournal)}", model.KeepFullJournal);
    }

    #endregion
}