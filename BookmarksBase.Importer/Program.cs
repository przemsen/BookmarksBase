using BookmarksBase.Importer;
using BookmarksBase.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Reflection;
using System.Text.RegularExpressions;

#region Setups

var configurationBuilder =  new ConfigurationBuilder()
        .SetBasePath(Directory.GetCurrentDirectory())
        .AddJsonFile("appsettings.importer.json", optional: false);
var configuration = configurationBuilder.Build();

var settingsDownloader = new DownloaderSettings();
var settingsGeneral = new GeneralSettings();
configuration.GetRequiredSection(nameof(DownloaderSettings)).Bind(settingsDownloader);
configuration.GetRequiredSection(nameof(GeneralSettings)).Bind(settingsGeneral);

var services = new ServiceCollection();
services.AddHttpClient(
    BookmarksImporterBase.Constants.DEFAULTHTTPCLIENT,
    c =>
    {
        c.DefaultRequestHeaders.UserAgent.ParseAdd(
            settingsDownloader.UserAgent);

        c.DefaultRequestHeaders.Accept.ParseAdd(
            "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");

        c.DefaultRequestHeaders.AcceptLanguage.ParseAdd(
            "pl,en-US;q=0.9,en;q=0.8");

        // Do not advertise zstd: SocketsHttpHandler cannot decompress it.
        c.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip, deflate, br");
        c.DefaultRequestHeaders.Add("DNT", "1");
        c.DefaultRequestHeaders.Add("Upgrade-Insecure-Requests", "1");
        c.DefaultRequestHeaders.Add("Priority", "u=0, i");
        c.DefaultRequestHeaders.Pragma.ParseAdd("no-cache");
        c.DefaultRequestHeaders.CacheControl = new() { NoCache = true };

        c.Timeout = TimeSpan.FromMilliseconds(settingsDownloader.Timeout);
        c.DefaultRequestVersion = HttpVersion.Version20;
        c.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5,
        UseCookies = true,
        CookieContainer = new CookieContainer(),
        AutomaticDecompression =
            DecompressionMethods.GZip |
            DecompressionMethods.Deflate |
            DecompressionMethods.Brotli,
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
        }
    }
);

var servicesProvider = services.BuildServiceProvider();
var httpClientFactory = servicesProvider.GetRequiredService<IHttpClientFactory>();

SetupTraceListeners();

#endregion

Trace.WriteLine($"BookmarksBase Importer {GetAssemblyVersionInfo()} <br />");
Trace.WriteLine("Default importer: Firefox <br />");

BookmarksBaseStorageService storage = null;
FirefoxBookmarksImporter fbi = null;

var options = new BookmarksImporterBase.Options(
        ThrottlerSemaphoreValue: BookmarksImporterBase.Constants.DEFAULT_THROTTLER_VALUE,
        LimitOfQueriedBookmarks: settingsGeneral.LimitOfQueriedBookmarks,
        SkipQueriedBookmarks: settingsGeneral.SkipQueriedBookmarks,
        ExceptionalUrls: settingsDownloader.ExceptionalUrls,
        ExcludeBookmarks: settingsGeneral.ExcludeBookmarks,
        UserAgent: settingsDownloader.UserAgent,
        TempDir: settingsDownloader.TempDir,
        CookieStealings: settingsGeneral.CookieStealings?.Select(
            x => new BookmarksImporterBase.StealCookie(x.ForUrl, x.WhereHostRLike)
        ) ?? Enumerable.Empty<BookmarksImporterBase.StealCookie>(),
        PlacesFilePath: settingsGeneral.PlacesFilePath,
        CookiesFilePath: settingsGeneral.CookiesFilePath,
        NodeJSFilePath: settingsDownloader.NodeJSPath,
        ScraperApiKey: settingsDownloader.ScraperApiKey
    );

try
{
    storage = new BookmarksBaseStorageService(
        BookmarksBaseStorageService.OperationMode.Writing,
        settingsGeneral.DatabaseFileName,
        inMemoryMode: false
    );

    fbi = new FirefoxBookmarksImporter(options, storage, httpClientFactory);

    IEnumerable<Bookmark> bookmarks = null;
    if (settingsGeneral.MockUrls?.Count is int and > 0)
    {
        bookmarks = (
            from url in settingsGeneral.MockUrls
            select new Bookmark
            {
                Url = url,
                DateAdded = DateTime.Now,
                ParentTitle = "Parent",
                Title = "Title"
            }
        ).ToList();
    }
    else
    {
        if (settingsGeneral.BackupExistingDatabaseToZip)
        {
            BackupExistingDatabaseToZip(settingsGeneral.DatabaseFileName);
        }

        int initialCount = settingsGeneral.LimitOfQueriedBookmarks switch
        {
            >0 => settingsGeneral.LimitOfQueriedBookmarks,
            _ => fbi.GetBookmarksCount()
        };

        bookmarks = fbi.GetBookmarks(initialCount);
        fbi.GetCookies();
        new BookmarksJsonExporter(bookmarks).WriteJson();
    }

    storage.PrepareTablesAndBeginTransaction();

    fbi.DownloadContents(bookmarks);
    storage.SaveBookmarksBase(bookmarks);

    storage.Commit();

    Trace.WriteLine("</body></html>");

    if (settingsGeneral.ConsoleReadKeyAtTheEnd is false)
    {
        return;
    }

    Trace.WriteLine("Press any key to continue...");
}
catch (FileNotFoundException e)
{
    Trace.WriteLine(e.Message);
    storage.Dispose();
    Environment.Exit(1);
}
finally
{
    storage?.Dispose();
    fbi?.Dispose();
}

Console.ReadKey();

//_________________________________________________________________________

#region Helper methods
static void SetupTraceListeners()
{
    var tr1 = new TextWriterTraceListenerWithHtmlFiler(Console.Out);
    var tr2 = new TextWriterTraceListener(File.CreateText("importer.log.htm"));
    tr2.Write(
@"<!doctype html>
<html lang=""en"">
<head>
<meta charset = ""utf-8"">
<title>BookmarksBase Importer log file</title>
<style>body{font-family: monospace; font-size: larger; width: 200vw;}</style>
</head>
<body>
");
    tr2.Flush();
    Trace.Listeners.Add(tr1);
    Trace.Listeners.Add(tr2);
    Trace.AutoFlush = true;
}

static void BackupExistingDatabaseToZip(string dbFileName)
{
    try
    {
        if (File.Exists(dbFileName))
        {
            if (File.Exists(dbFileName + ".zip"))
            {
                File.Delete(dbFileName + ".zip");
            }
            using var zip = ZipFile.Open(dbFileName + ".zip", ZipArchiveMode.Create);
            zip.CreateEntryFromFile(dbFileName, dbFileName);

            Trace.WriteLine("Previous database file has been archived to " + dbFileName + ".zip");
        }
    }
    catch (Exception e)
    {
        Trace.WriteLine("Exception while trying to archive previous database file:");
        Trace.WriteLine(e.Message);
    }
}

static string GetAssemblyVersionInfo()
{
    var theAssembly = System.Reflection.Assembly.GetExecutingAssembly();
    var fvi = FileVersionInfo.GetVersionInfo(theAssembly.Location);
    var inforVersion = theAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion;
    return $"{fvi.FileMajorPart}.{fvi.FileMinorPart} — Build {inforVersion}";
}

#endregion

class TextWriterTraceListenerWithHtmlFiler : TextWriterTraceListener
{
    private static readonly Regex _htmlFilterRegex = new ("<.*?>", RegexOptions.Compiled);

    public TextWriterTraceListenerWithHtmlFiler(TextWriter writer) : base(writer)
    {

    }

    public override void WriteLine(string message)
    {
        message = _htmlFilterRegex.Replace(message, string.Empty);
        base.WriteLine(message);
    }

}
