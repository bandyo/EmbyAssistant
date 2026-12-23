define(['connectionManager', 'globalize', 'loading', 'toast', 'confirm', 'dialog'], function (connectionManager, globalize, loading, toast, confirm, dialog) {
    function postJson(url, data) {
        let apiClient = connectionManager.currentApiClient();
        return apiClient.ajax({
            type: 'POST',
            url: url,
            data: JSON.stringify(data || {}),
            contentType: 'application/json'
        });
    }

    return {
        copy: function (libraryId) {
            loading.show();
            let apiClient = connectionManager.currentApiClient();
            postJson(apiClient.getUrl('Library/VirtualFolders/Copy'), { Id: libraryId }).finally(() => {
                loading.hide();
                toast('复制媒体库成功');
            });
        },

        remove: function (libraryId, libraryName) {
            confirm({
                text: globalize.translate('MessageAreYouSureYouWishToRemoveLibrary').replace('{0}', libraryName),
                title: globalize.translate('HeaderRemoveLibrary'),
                confirmText: globalize.translate('Remove'),
                primary: 'cancel'
            }).then(function () {
                loading.show();
                let apiClient = connectionManager.currentApiClient();
                postJson(apiClient.getUrl('Library/VirtualFolders/Delete') + '?refreshLibrary=false&id=' + libraryId, {}).finally(() => {
                    loading.hide();
                    toast('移除合集媒体库成功');
                });
            });
        },

        traverse: function (itemId) {
            loading.show();
            let apiClient = connectionManager.currentApiClient();
            let q = new URLSearchParams({
                Recursive: true,
                ImageRefreshMode: 'Default',
                MetadataRefreshMode: 'Default',
                ReplaceAllImages: false,
                ReplaceAllMetadata: false
            }).toString();
            postJson(apiClient.getUrl(`Items/${itemId}/Refresh`) + `?${q}`, {}).finally(() => {
                loading.hide();
                toast(globalize.translate('ScanningLibraryFilesDots'));
            });
        },

        delver: function (itemId, itemName, itemType) {
            let apiClient = connectionManager.currentApiClient();
            function runDelete(deleteParent) {
                loading.show();
                let url = apiClient.getUrl(`Items/${itemId}/DeleteVersion` + (deleteParent ? '?DeleteParent=true' : ''));
                postJson(url, {}).finally(() => {
                    loading.hide();
                    toast('删除版本成功');
                });
            }

            if (itemType === 'Movie') {
                confirm({
                    text: globalize.translate('ConfirmDeleteItems') + '\n\n' + itemName,
                    title: globalize.translate('HeaderDeleteItem'),
                    confirmText: globalize.translate('Delete'),
                    primary: 'cancel'
                }).then(() => runDelete(false));
            } else {
                dialog({
                    text: globalize.translate('ConfirmDeleteItems') + '\n\n' + itemName,
                    title: globalize.translate('HeaderDeleteItem'),
                    buttons: [
                        { name: globalize.translate('Cancel'), id: 'cancel', type: 'submit' },
                        { name: '仅删除此集版本', id: 'ep', type: 'cancel' },
                        { name: '删除同版本整季', id: 'season', type: 'cancel' }
                    ]
                }).then(id => {
                    if (id === 'ep') runDelete(false);
                    else if (id === 'season') runDelete(true);
                });
            }
        },

        lock: function (itemId, lockData) {
            let apiClient = connectionManager.currentApiClient();
            return postJson(apiClient.getUrl(`Items/${itemId}/Lock`) + `?LockData=${lockData}`, {});
        },

        clearBatch: function (items, actionEndpoint, title) {
            confirm({
                text: `确定对选中的 ${items.length} 个项目执行“${title}”吗？`,
                title: title,
                confirmText: globalize.translate('Clear'),
                primary: 'cancel'
            }).then(function () {
                loading.show();
                let apiClient = connectionManager.currentApiClient();
                Promise.all(items.map(item => postJson(apiClient.getUrl(`Items/${item.Id}/${actionEndpoint}`), {}))).finally(() => {
                    loading.hide();
                    toast(`${title}成功`);
                });
            });
        },

        deletePerson: function (personId, personName) {
            confirm({
                text: `确定删除重复/分裂的演员记录“${personName}”吗？`,
                title: '删除此演员',
                confirmText: globalize.translate('Delete'),
                primary: 'cancel'
            }).then(function () {
                loading.show();
                let apiClient = connectionManager.currentApiClient();
                postJson(apiClient.getUrl(`Persons/${personId}/DeleteSingle`), {}).finally(() => {
                    loading.hide();
                    toast(`已删除演员：${personName}`);
                });
            });
        }
    };
});
