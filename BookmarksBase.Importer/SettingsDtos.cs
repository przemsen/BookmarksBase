using System.Collections.Generic;

namespace BookmarksBase.Importer;

class DownloaderSettings
{
    public string UserAgent { get; set; }
    public int Timeout { get; set; }
    public List<string> ExceptionalUrls { get; set; }
    public string TempDir { get; set; }
    public string NodeJSPath { get; set; }
    public string ScraperApiKey { get; set; }
}

class GeneralSettings
{
    public IList<string> MockUrls { get; set; }
    public List<string> ExcludeBookmarks { get; set; }
    public int LimitOfQueriedBookmarks { get; set; }
    public int SkipQueriedBookmarks { get; set; }
    public bool BackupExistingDatabaseToZip { get; set; }
    public bool ConsoleReadKeyAtTheEnd { get; set; }
    public string DatabaseFileName { get; set; }
    public string PlacesFilePath { get; set; }
    public string CookiesFilePath { get; set; }
    public IEnumerable<StealCookie> CookieStealings { get; set; }
}

class StealCookie
{
    public string ForUrl { get; set; }
    public string WhereHostRLike { get; set; }
}