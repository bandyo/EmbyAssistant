using EmbyAssistant.Properties;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyAssistant.ScheduledTask
{
    public class DeletePersonTask : IScheduledTask, IConfigurableScheduledTask
    {
        private readonly ILibraryManager _libraryManager;
        public DeletePersonTask(ILibraryManager libraryManager) => _libraryManager = libraryManager;

        public Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var persons = _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { nameof(Person) } });
            _libraryManager.DeleteItems(persons.Select(p => p.InternalId).ToArray());
            progress.Report(100.0);
            return Task.CompletedTask;
        }

        public string Category => Resources.PluginTitle;
        public string Key => "EmbyAssistantDeletePersonTask";
        public string Description => "调试任务：清空全部演职人员记录";
        public string Name => "Delete Persons";
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
        public bool IsHidden => !Plugin.Instance.DebugMode;
        public bool IsEnabled => Plugin.Instance.DebugMode;
        public bool IsLogged => true;
    }
}
