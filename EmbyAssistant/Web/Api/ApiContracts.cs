using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using System.IO;

namespace EmbyAssistant.Web.Api
{
    [Route("/Items/SyncMediaInfo", "POST")]
    [Authenticated(Roles = "Admin")]
    public class SyncMediaInfoRequest : IRequiresRequestStream, IReturn<string>
    {
        [ApiMember(Name = "Id", Description = "Item Id (takes precedence over Path)", IsRequired = false, DataType = "string", ParameterType = "query")]
        public string Id { get; set; }

        [ApiMember(Name = "Path", Description = "URL-encoded Emby media file Path", IsRequired = false, DataType = "string", ParameterType = "query")]
        public string Path { get; set; }

        public Stream RequestStream { get; set; }
    }

    [Route("/Library/VirtualFolders/Copy", "POST")]
    [Authenticated(Roles = "Admin")]
    public class CopyVirtualFolder : IReturnVoid, IReturn
    {
        public string Id { get; set; }
    }

    [Route("/Items/{Id}/DeleteVersion", "POST")]
    [Authenticated]
    public class DeleteVersion : IReturnVoid, IReturn
    {
        [ApiMember(Name = "Id", IsRequired = true, DataType = "string", ParameterType = "path")]
        public string Id { get; set; }

        [ApiMember(Name = "DeleteParent", IsRequired = false, DataType = "bool", ParameterType = "query")]
        public bool DeleteParent { get; set; }
    }

    [Route("/Items/{ItemId}/Lock", "POST")]
    [Authenticated(Roles = "Admin")]
    public class LockItem : IReturnVoid, IReturn
    {
        [ApiMember(Name = "ItemId", IsRequired = true, DataType = "string", ParameterType = "path")]
        public string ItemId { get; set; }

        [ApiMember(Name = "LockData", IsRequired = true, DataType = "bool", ParameterType = "query")]
        public bool LockData { get; set; }
    }

    [Route("/Items/{Id}/ClearIntro", "POST")]
    [Authenticated(Roles = "Admin")]
    public class ClearIntro : IReturnVoid, IReturn
    {
        [ApiMember(Name = "Id", IsRequired = true, DataType = "string", ParameterType = "path")]
        public string Id { get; set; }
    }

    [Route("/Items/{Id}/ClearChapterImages", "POST")]
    [Authenticated(Roles = "Admin")]
    public class ClearChapterImages : IReturnVoid, IReturn
    {
        [ApiMember(Name = "Id", IsRequired = true, DataType = "string", ParameterType = "path")]
        public string Id { get; set; }
    }

    [Route("/Items/{Id}/ClearMediaInfo", "POST")]
    [Authenticated(Roles = "Admin")]
    public class ClearMediaInfo : IReturnVoid, IReturn
    {
        [ApiMember(Name = "Id", IsRequired = true, DataType = "string", ParameterType = "path")]
        public string Id { get; set; }
    }

    [Route("/Persons/{Id}/DeleteSingle", "POST")]
    [Authenticated(Roles = "Admin")]
    public class DeleteSinglePerson : IReturnVoid, IReturn
    {
        [ApiMember(Name = "Id", IsRequired = true, DataType = "string", ParameterType = "path")]
        public string Id { get; set; }
    }

    [Route("/EmbyAssistant/Douban/ApplyAll", "POST")]
    [Authenticated(Roles = "Admin")]
    public class ApplyAllDoubanMetadata : IReturn<object>
    {
    }

    [Route("/EmbyAssistant/SearchIndex/Status", "GET")]
    [Authenticated(Roles = "Admin")]
    public class GetSearchIndexStatus : IReturn<object>
    {
    }

    [Route("/{Web}/modules/shortcuts.js", "GET", IsHidden = true)]
    [Unauthenticated]
    public class GetShortcutMenu
    {
        public string Web { get; set; }
    }

    [Route("/{Web}/components/embyassistant/embyassistant.js", "GET", IsHidden = true)]
    [Unauthenticated]
    public class GetEmbyAssistantJs
    {
        public string Web { get; set; }
    }
}
