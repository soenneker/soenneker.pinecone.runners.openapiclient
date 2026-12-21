using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Soenneker.Extensions.String;
using Soenneker.Git.Util.Abstract;
using Soenneker.OpenApi.Fixer.Abstract;
using Soenneker.OpenApi.Merger.Abstract;
using Soenneker.Pinecone.Runners.OpenApiClient.Utils.Abstract;
using Soenneker.Utils.Dotnet.Abstract;
using Soenneker.Utils.Environment;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.ValueTask;
using Soenneker.Kiota.Util.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.Path.Abstract;
using System.Collections.Generic;
using Soenneker.OpenApi.Fixer;
using Soenneker.Utils.Yaml.Abstract;

namespace Soenneker.Pinecone.Runners.OpenApiClient.Utils;

///<inheritdoc cref="IFileOperationsUtil"/>
public sealed class FileOperationsUtil : IFileOperationsUtil
{
    private static readonly Action<ILogger, string, Exception?> _fileDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted file: {FilePath}");
    private static readonly Action<ILogger, string, Exception?> _directoryDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted empty directory: {DirectoryPath}");

    private const string _pineconeApiGitUrl = "https://github.com/pinecone-io/pinecone-api";

    private static readonly Action<ILogger, string, Exception?> _converting =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Converting Pinecone OpenAPI YAML to JSON: {FilePath}");

    private readonly ILogger<FileOperationsUtil> _logger;
    private readonly IGitUtil _gitUtil;
    private readonly IDotnetUtil _dotnetUtil;
    private readonly IKiotaUtil _kiotaUtil;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IPathUtil _pathUtil;
    private readonly IOpenApiMerger _openApiMerger;
    private readonly IOpenApiFixer _openApiFixer;
    private readonly IYamlUtil _yamlUtil;

    public FileOperationsUtil(ILogger<FileOperationsUtil> logger, IGitUtil gitUtil, IDotnetUtil dotnetUtil, IFileUtil fileUtil, IDirectoryUtil directoryUtil,
        IPathUtil pathUtil, IOpenApiMerger openApiMerger, IYamlUtil yamlUtil, IKiotaUtil kiotaUtil, IOpenApiFixer openApiFixer)
    {
        _logger = logger;
        _gitUtil = gitUtil;
        _dotnetUtil = dotnetUtil;
        _kiotaUtil = kiotaUtil;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
        _pathUtil = pathUtil;
        _openApiMerger = openApiMerger;
        _openApiFixer = openApiFixer;
        _yamlUtil = yamlUtil;
    }

    public async ValueTask Process(CancellationToken cancellationToken = default)
    {
        string gitDirectory = await _gitUtil.CloneToTempDirectory($"https://github.com/soenneker/{Constants.Library.ToLowerInvariantFast()}",
            cancellationToken: cancellationToken);

        string targetFilePath = Path.Combine(gitDirectory, "openapi.json");

        await _fileUtil.DeleteIfExists(targetFilePath, cancellationToken: cancellationToken);

        string pineconeApiDirectory = await _gitUtil.CloneToTempDirectory(_pineconeApiGitUrl, cancellationToken: cancellationToken);

        string latestSpecDirectory = await GetLatestSpecDirectory(pineconeApiDirectory, cancellationToken).NoSync();

        _logger.LogInformation("Using Pinecone OpenAPI directory: {Directory}", latestSpecDirectory);

        string jsonDirectory = await ConvertOasYamlFilesToJson(latestSpecDirectory, cancellationToken);

        await _openApiFixer.FixOperationLinks(jsonDirectory, cancellationToken).NoSync();

        OpenApiDocument merged = await _openApiMerger.MergeDirectory(jsonDirectory, cancellationToken).NoSync();
        string json = _openApiMerger.ToJson(merged);

        await _fileUtil.Write(targetFilePath, json, true, cancellationToken);

        string fixedFilePath = Path.Combine(gitDirectory, "fixed.json");
        await _fileUtil.DeleteIfExists(fixedFilePath, cancellationToken: cancellationToken);
        await _openApiFixer.Fix(targetFilePath, fixedFilePath, new OpenApiFixerOptions { StripDateSuffixesFromGeneratedNames = true }, cancellationToken)
                           .NoSync();

        await _kiotaUtil.EnsureInstalled(cancellationToken);

        string srcDirectory = Path.Combine(gitDirectory, "src", Constants.Library);

        await DeleteAllExceptCsproj(srcDirectory, cancellationToken);

        await _kiotaUtil.Generate(fixedFilePath, "PineconeOpenApiClient", Constants.Library, gitDirectory, cancellationToken).NoSync();
        await _openApiFixer.SanitizeGeneratedEnumMembers(srcDirectory, cancellationToken).NoSync();

        await BuildAndPush(gitDirectory, srcDirectory, cancellationToken).NoSync();
    }

    private async ValueTask<string> GetLatestSpecDirectory(string repositoryDirectory, CancellationToken cancellationToken)
    {
        List<string> allDirectories = await _directoryUtil.GetAllDirectories(repositoryDirectory, cancellationToken).NoSync();
        return SelectLatestDirectory(allDirectories)
            ?? throw new InvalidOperationException($"No Pinecone OpenAPI version directories were found in '{repositoryDirectory}'.");
    }

    private static string? SelectLatestDirectory(List<string> directories)
    {
        string? latest = null;
        ReadOnlySpan<char> best = default;
        foreach (string directory in directories)
        {
            ReadOnlySpan<char> name = Path.GetFileName(directory.AsSpan());
            if (name.Length != 7 || name[4] != '-' || name.SequenceCompareTo(best) <= 0)
                continue;

            if (char.IsDigit(name[0]) && char.IsDigit(name[1]) && char.IsDigit(name[2]) && char.IsDigit(name[3]) &&
                char.IsDigit(name[5]) && char.IsDigit(name[6]))
            {
                best = name;
                latest = directory;
            }
        }

        return latest;
    }

    private async ValueTask<string> ConvertOasYamlFilesToJson(string sourceDirectory, CancellationToken cancellationToken)
    {
        string jsonDirectory = await _pathUtil.GetUniqueTempDirectory("pinecone-openapi-json", cancellationToken: cancellationToken).NoSync();

        List<string> yamlFiles = await _directoryUtil.GetFilesByExtension(sourceDirectory, ".yaml", recursive: false, cancellationToken).NoSync();
        string[] filePaths = yamlFiles.Where(static path => path.EndsWith(".oas.yaml", StringComparison.OrdinalIgnoreCase))
                                      .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToArray();

        if (filePaths.Length == 0)
            throw new InvalidOperationException($"No .oas.yaml files were found in '{sourceDirectory}'.");

        foreach (string filePath in filePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            ReadOnlySpan<char> fileName = Path.GetFileName(filePath.AsSpan());
            string targetJsonPath = Path.Join(jsonDirectory, string.Concat(fileName[..^".oas.yaml".Length], ".json"));

            _converting(_logger, filePath, null);
            await _yamlUtil.SaveAsJson(filePath, targetJsonPath, true, cancellationToken).NoSync();
        }

        return jsonDirectory;
    }

    /// <summary>
    /// Deletes all except csproj.
    /// </summary>
    /// <param name="directoryPath">The directory path.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async ValueTask DeleteAllExceptCsproj(string directoryPath, CancellationToken cancellationToken = default)
    {
        if (!(await _directoryUtil.Exists(directoryPath, cancellationToken)))
        {
            _logger.LogWarning("Directory does not exist: {DirectoryPath}", directoryPath);
            return;
        }

        try
        {
            // Delete all files except .csproj
            List<string> files = await _directoryUtil.GetFilesByExtension(directoryPath, "", true, cancellationToken);
            foreach (string file in files)
            {
                if (!file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await _fileUtil.Delete(file, ignoreMissing: true, log: false, cancellationToken);
                        _fileDeleted(_logger, file, null);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to delete file: {FilePath}", file);
                    }
                }
            }

            // Delete all empty subdirectories
            List<string> dirs = await _directoryUtil.GetAllDirectoriesRecursively(directoryPath, cancellationToken);
            // Process children before parents without allocating LINQ sorting buffers.
            dirs.Sort(static (left, right) => right.Length.CompareTo(left.Length));
            foreach (string dir in dirs)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!System.IO.Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        await _directoryUtil.Delete(dir, cancellationToken);
                        _directoryDeleted(_logger, dir, null);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to delete directory: {DirectoryPath}", dir);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while cleaning the directory: {DirectoryPath}", directoryPath);
        }
    }

    private async ValueTask BuildAndPush(string gitDirectory, string srcDirectory, CancellationToken cancellationToken)
    {
        string projFilePath = Path.Combine(srcDirectory, Constants.Library + ".csproj");

        bool successful = await _dotnetUtil.Build(projFilePath, true, "Release", restore: true, cancellationToken: cancellationToken);

        if (!successful)
        {
            _logger.LogError("Build was not successful, exiting...");
            return;
        }

        string gitHubToken = EnvironmentUtil.GetVariableStrict("GH__TOKEN");
        string name = EnvironmentUtil.GetVariableStrict("GIT__NAME");
        string email = EnvironmentUtil.GetVariableStrict("GIT__EMAIL");

        await _gitUtil.CommitAndPush(gitDirectory, $"Update {Constants.Library}", gitHubToken, name, email, cancellationToken);
    }
}
