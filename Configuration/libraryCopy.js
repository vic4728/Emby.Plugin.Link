define(['require', 'globalize'], function (require, globalize) {
    'use strict';

    var commandSource = {
        getCommands: function (options) {
            if (!options || !options.items || options.items.length !== 1) {
                return [];
            }

            var item = options.items[0];
            if (!item || !item.LibraryOptions || item.Type !== 'VirtualFolder') {
                return [];
            }

            return [{
                name: globalize.translate('Copy') || '复制',
                id: 'link-library-copy',
                icon: 'content_copy'
            }];
        },

        executeCommand: function (command, items) {
            if (!items || items.length !== 1 || command.id !== 'link-library-copy') {
                return;
            }

            var apiClient = ApiClient;
            return apiClient.ajax({
                type: 'POST',
                url: apiClient.getUrl('Library/VirtualFolders/Copy'),
                data: JSON.stringify({ Id: items[0].Id }),
                contentType: 'application/json'
            }).then(function (result) {
                Dashboard.alert('已复制媒体库：' + result.Name);
                Dashboard.navigate('library.html');
            });
        }
    };

    require(['components/itemmanager/itemmanager'], function (itemmanager) {
        if (itemmanager && itemmanager.registerCommandSource) {
            itemmanager.registerCommandSource(commandSource);
        }
    });
});
