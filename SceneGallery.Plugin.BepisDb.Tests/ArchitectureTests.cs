using NetArchTest.Rules;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.BepisDb.Tests;

public sealed class ArchitectureTests
{
    private static readonly System.Reflection.Assembly PluginAssembly = typeof(BepisDbPlugin).Assembly;

    [Fact]
    public void EveryProviderType_HasAnExplicitArchitecturalHome()
    {
        Type[] adapter = [typeof(BepisDbPlugin)];
        Type[] workflow = [typeof(BepisDbRuntime), typeof(BepisDbFetchCoordinator), typeof(BepisDbSessionOwner)];
        Type[] transport = [typeof(IBepisDbFetcher), typeof(CookieHttpFetcher), typeof(BepisDbFetchResult), typeof(BepisDbFetchStatus)];
        Type[] challenge = [typeof(IBepisDbChallengeSolver), typeof(BepisDbChallengeCookies), typeof(BepisDbWebViewChallengeSolver)];
        Type[] storage = [typeof(ArtworkDiskCache), typeof(SessionCookies)];
        Type[] parsingAndMapping =
        [
            typeof(BepisDbFilenameParser), typeof(BepisDbAuthorFolderNameParser),
            typeof(BepisDbCategory), typeof(BepisDbCategoryHelper), typeof(BepisDbResponseParser),
            typeof(BepisDbCardParseResult), typeof(BepisDbCardMapper),
            typeof(BepisDbApiResponse), typeof(BepisDbApiData), typeof(BepisDbCardData),
            typeof(BepisDbUploader), typeof(BepisDbTag), typeof(BepisDbCardMetadata),
        ];
        var expected = adapter.Concat(workflow).Concat(transport).Concat(challenge).Concat(storage).Concat(parsingAndMapping).ToArray();
        var providerNamespace = typeof(BepisDbPlugin).Namespace!;
        var actual = PluginAssembly.GetTypes().Where(type => !type.IsNested &&
            (type.Namespace == providerNamespace ||
             type.Namespace?.StartsWith(providerNamespace + ".", StringComparison.Ordinal) == true))
            .OrderBy(type => type.FullName).ToArray();

        Assert.Equal(expected.Length, expected.Distinct().Count());
        Assert.Equal(expected.OrderBy(type => type.FullName), actual);
    }

    [Theory]
    [InlineData("^BepisDbPlugin$", "System.Net.Http")]
    [InlineData("^BepisDbPlugin$", "System.Text.Json")]
    [InlineData("^BepisDbPlugin$", "System.IO")]
    [InlineData("^BepisDbFetchCoordinator$", "System.Net.Http")]
    [InlineData("^BepisDbFetchCoordinator$", "Microsoft.Web.WebView2")]
    [InlineData("^BepisDbFetchCoordinator$", "SceneGallery.PluginCore.WebView")]
    [InlineData("^BepisDbFetchCoordinator$", "SceneGallery.Plugin.BepisDb.CookieHttpFetcher")]
    [InlineData("^BepisDbFetchCoordinator$", "SceneGallery.Plugin.BepisDb.BepisDbRuntime")]
    [InlineData("^BepisDbRuntime$", "Microsoft.Web.WebView2")]
    [InlineData("^BepisDbRuntime$", "SceneGallery.PluginCore.WebView")]
    [InlineData("^(CookieHttpFetcher|BepisDbSessionOwner|ArtworkDiskCache|SessionCookies)$", "SceneGallery.Plugin.BepisDb.BepisDbFetchCoordinator")]
    [InlineData("^(CookieHttpFetcher|BepisDbSessionOwner|ArtworkDiskCache|SessionCookies)$", "SceneGallery.Plugin.BepisDb.BepisDbRuntime")]
    [InlineData("^(CookieHttpFetcher|BepisDbSessionOwner|ArtworkDiskCache|SessionCookies)$", "SceneGallery.Plugin.BepisDb.BepisDbPlugin")]
    [InlineData("^(CookieHttpFetcher|BepisDbSessionOwner|ArtworkDiskCache|SessionCookies)$", "SceneGallery.Plugin.BepisDb.BepisDbWebViewChallengeSolver")]
    [InlineData("^(ArtworkDiskCache|SessionCookies)$", "System.Net.Http")]
    [InlineData("^BepisDbResponseParser$", "System.Net.Http")]
    [InlineData("^BepisDbResponseParser$", "System.IO")]
    [InlineData("^BepisDbResponseParser$", "SceneGallery.Plugin.BepisDb.ArtworkDiskCache")]
    [InlineData("^(BepisDbResponseParser|BepisDbFilenameParser|BepisDbAuthorFolderNameParser|BepisDbCategoryHelper)$", "SceneGallery.Plugin.BepisDb.BepisDbRuntime")]
    public void Layers_RespectDependencyDirection(string selectedTypePattern, string forbiddenDependency)
    {
        var selected = Types.InAssembly(PluginAssembly).That().HaveNameMatching(selectedTypePattern);
        Assert.Equal(selectedTypePattern.Count(character => character == '|') + 1, selected.GetTypes().Count());
        var result = selected.ShouldNot().HaveDependencyOn(forbiddenDependency).GetResult();
        Assert.True(result.IsSuccessful, $"{selectedTypePattern} must not depend on {forbiddenDependency}: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    [Fact]
    public void ImplementationAndSourcePackages_DoNotExpandThePublicSdkSurface()
    {
        Assert.Equal([typeof(BepisDbPlugin)], PluginAssembly.GetExportedTypes());
        var expectedCapabilities = new[]
        {
            typeof(IPlugin), typeof(IArtworkSource), typeof(IAuthorSource), typeof(IAsyncDisposable),
        };
        Assert.Equal(expectedCapabilities.SelectMany(type => type.GetInterfaces().Append(type)).Distinct().OrderBy(type => type.FullName),
            typeof(BepisDbPlugin).GetInterfaces().OrderBy(type => type.FullName));
        Assert.NotNull(typeof(BepisDbPlugin).GetConstructor(Type.EmptyTypes));
        Assert.Equal(new[]
        {
            "DisposeAsync", "FetchAsync", "GetArtworkUrl", "GetAuthorAsync", "GetProfileUrl", "InitializeAsync",
            "TryParseUrl", "get_CanRefresh", "get_Destination", "get_ProviderId",
        }, typeof(BepisDbPlugin).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.DeclaredOnly).Select(method => method.Name).OrderBy(name => name, StringComparer.Ordinal));
        var references = PluginAssembly.GetReferencedAssemblies();
        Assert.DoesNotContain(references, reference => reference.Name!.StartsWith("SceneGallery.PluginCommon", StringComparison.Ordinal));
        Assert.DoesNotContain(references, reference => reference.Name is "NetArchTest.Rules" or "xunit.core");
        Assert.DoesNotContain(references, reference => reference.Name!.StartsWith("KoikatsuSceneGallery", StringComparison.Ordinal)
            || reference.Name.StartsWith("SceneGallery.Plugin.", StringComparison.Ordinal));
        Assert.Equal(new Version(2, 0, 0, 0), Assert.Single(references, reference => reference.Name == "SceneGallery.PluginSdk").Version);
        Assert.Equal(new Version(1, 0, 0, 0), Assert.Single(references, reference => reference.Name == "SceneGallery.PluginCore").Version);
    }

    [Fact]
    public void HttpTransport_RemainsInjectableForOfflineTests()
        => Assert.Contains(typeof(CookieHttpFetcher).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic),
            constructor => constructor.GetParameters().Any(parameter => parameter.ParameterType == typeof(HttpMessageHandler)));

    [Theory]
    [InlineData(nameof(ArchitectureFixtures.Construction), false)]
    [InlineData(nameof(ArchitectureFixtures.StaticCall), false)]
    [InlineData(nameof(ArchitectureFixtures.AsyncCall), false)]
    [InlineData(nameof(ArchitectureFixtures.Pure), true)]
    public void DependencyGuard_InspectsConstructionStaticCallsAndAsyncBodies(string name, bool valid)
    {
        var selected = Types.InAssembly(typeof(ArchitectureTests).Assembly).That().HaveName(name);
        Assert.Single(selected.GetTypes());
        Assert.Equal(valid, selected.ShouldNot().HaveDependencyOn(typeof(ArchitectureFixtures.Dependency).FullName!).GetResult().IsSuccessful);
    }
}
