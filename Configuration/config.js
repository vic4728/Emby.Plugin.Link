define(['baseView', 'loading', 'globalize'], function (BaseView, loading, globalize) {
    'use strict';

    var pluginId = '7e2f3b91-4c6a-4e8d-9a52-3f1d0b6c8e47';

    function loadPage(page, config) {
        page.querySelector('.txtServerUrl').value = config.ServerUrl || '';
        page.querySelector('.txtApiKey').value = config.ApiKey || '';
        page.querySelector('.txtEventToken').value = config.EventToken || '';
        page.querySelector('.numDebounce').value = config.DebounceSeconds || 15;
        page.querySelector('.chkMovies').checked = config.SyncMovies !== false;
        page.querySelector('.chkEpisodes').checked = config.SyncEpisodes !== false;
        page.querySelector('.chkHarmonyPatches').checked = config.EnableHarmonyPatches !== false;
        page.querySelector('.chkAllowScrape').checked = config.AllowEmbyOnlineScrape !== false;
        page.querySelector('.numSuppressWindow').value = config.SuppressWindowSeconds || 5;
        page.querySelector('.txtVicetkUrl').value = config.VicetkUrl || '';
        page.querySelector('.txtVicetkToken').value = config.VicetkToken || '';
        page.querySelector('.numRestoreDelayEpisode').value = config.RestoreDelayEpisodeSeconds || 3;
        page.querySelector('.numRestoreDelayRoot').value = config.RestoreDelayRootSeconds || 12;
        page.querySelector('.numRestoreConcurrency').value = config.RestoreConcurrency || 4;
        page.querySelector('.chkAllowDowngrade').checked = config.AllowStreamDowngrade === true;
        page.querySelector('.chkChineseSearch').checked = config.EnableChineseSearch !== false;
        page.querySelector('.numSearchMaxResults').value = config.ChineseSearchMaxResults || 200;
        page.querySelector('.chkEventRelay').checked = config.EnableEventRelay !== false;
        page.querySelector('.chkEventRelayAdvanced').checked = config.EnableEventRelayAdvanced === true;
        page.querySelector('.numPlaybackRateLimit').value = config.PlaybackRateLimitPerItem || 1;
        page.querySelector('.numEventQueueMax').value = config.EventQueueMax || 2000;
        page.querySelector('.txtManualEditUaIgnore').value = config.ManualEditUaIgnore || 'python-requests,python-urllib,ETK,VICETK,Go-http-client';
        page.querySelector('.numEventRetryInitialMs').value = config.EventRetryInitialMs || 2000;
        page.querySelector('.chkImageProvider').checked = config.EnableImageProvider !== false;
        page.querySelector('.selImageDownloadMode').value = config.ImageDownloadMode || 'respect';
        page.querySelector('.txtImageProxyAllowedHosts').value = config.ImageProxyAllowedHosts || 'image.tmdb.org,assets.fanart.tv,doubanio.com';
        loading.hide();
    }

    function onSubmit(e) {
        loading.show();

        var form = this;
        var page = form.closest('.page');

        ApiClient.getJSON(ApiClient.getUrl('Plugins/' + pluginId + '/Configuration')).then(function (config) {
            config.ServerUrl = page.querySelector('.txtServerUrl').value.trim();
            config.ApiKey = page.querySelector('.txtApiKey').value.trim();
            config.EventToken = page.querySelector('.txtEventToken').value.trim();
            config.DebounceSeconds = parseInt(page.querySelector('.numDebounce').value, 10) || 15;
            config.SyncMovies = page.querySelector('.chkMovies').checked;
            config.SyncEpisodes = page.querySelector('.chkEpisodes').checked;
            config.EnableHarmonyPatches = page.querySelector('.chkHarmonyPatches').checked;
            config.AllowEmbyOnlineScrape = page.querySelector('.chkAllowScrape').checked;
            config.SuppressWindowSeconds = parseInt(page.querySelector('.numSuppressWindow').value, 10) || 5;
            config.VicetkUrl = page.querySelector('.txtVicetkUrl').value.trim();
            config.VicetkToken = page.querySelector('.txtVicetkToken').value.trim();
            config.RestoreDelayEpisodeSeconds = parseInt(page.querySelector('.numRestoreDelayEpisode').value, 10);
            config.RestoreDelayRootSeconds = parseInt(page.querySelector('.numRestoreDelayRoot').value, 10);
            config.RestoreConcurrency = parseInt(page.querySelector('.numRestoreConcurrency').value, 10);
            config.AllowStreamDowngrade = page.querySelector('.chkAllowDowngrade').checked;
            config.EnableChineseSearch = page.querySelector('.chkChineseSearch').checked;
            config.ChineseSearchMaxResults = parseInt(page.querySelector('.numSearchMaxResults').value, 10);

            // 0 是合法值（= 不等待），但不能是 NaN：手输空值时回落到默认值，避免存成 0 秒把 12s 那个「等一季探完」的语义抹掉
            if (isNaN(config.RestoreDelayEpisodeSeconds)) {
                config.RestoreDelayEpisodeSeconds = 3;
            }
            if (isNaN(config.RestoreDelayRootSeconds)) {
                config.RestoreDelayRootSeconds = 12;
            }
            if (!config.RestoreConcurrency || config.RestoreConcurrency < 1) {
                config.RestoreConcurrency = 4;
            }

            config.EnableEventRelay = page.querySelector('.chkEventRelay').checked;
            config.EnableEventRelayAdvanced = page.querySelector('.chkEventRelayAdvanced').checked;
            config.PlaybackRateLimitPerItem = parseInt(page.querySelector('.numPlaybackRateLimit').value, 10);
            config.EventQueueMax = parseInt(page.querySelector('.numEventQueueMax').value, 10);
            config.ManualEditUaIgnore = page.querySelector('.txtManualEditUaIgnore').value.trim();
            config.EventRetryInitialMs = parseInt(page.querySelector('.numEventRetryInitialMs').value, 10);

            if (!config.PlaybackRateLimitPerItem || config.PlaybackRateLimitPerItem < 1) {
                config.PlaybackRateLimitPerItem = 1;
            }
            if (!config.EventQueueMax || config.EventQueueMax < 100) {
                config.EventQueueMax = 2000;
            }
            if (!config.EventRetryInitialMs || config.EventRetryInitialMs < 500) {
                config.EventRetryInitialMs = 2000;
            }

            config.EnableImageProvider = page.querySelector('.chkImageProvider').checked;
            config.ImageDownloadMode = page.querySelector('.selImageDownloadMode').value || 'respect';
            config.ImageProxyAllowedHosts = page.querySelector('.txtImageProxyAllowedHosts').value.trim();
            // 搜索结果上限：20 起步（低于 20 没意义），NaN/越界回落默认
            if (isNaN(config.ChineseSearchMaxResults) || config.ChineseSearchMaxResults < 20) {
                config.ChineseSearchMaxResults = 200;
            }

            ApiClient.updatePluginConfiguration(pluginId, config).then(function (result) {
                Dashboard.processPluginConfigurationUpdateResult(result);
                loading.hide();
            });
        });

        e.preventDefault();
        e.stopPropagation();
        return false;
    }

    function View(view, params) {
        BaseView.apply(this, arguments);

        var page = view;

        page.querySelector('form').addEventListener('submit', onSubmit);
    }

    Object.assign(View.prototype, BaseView.prototype);

    View.prototype.onResume = function (options) {

        BaseView.prototype.onResume.apply(this, arguments);

        loading.show();

        var page = this.view;

        ApiClient.getJSON(ApiClient.getUrl('Plugins/' + pluginId + '/Configuration')).then(function (config) {
            loadPage(page, config);
        });
    };

    return View;
});
