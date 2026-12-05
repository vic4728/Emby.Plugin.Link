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
