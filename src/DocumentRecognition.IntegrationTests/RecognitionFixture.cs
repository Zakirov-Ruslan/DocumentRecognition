using DocumentRecognition.Application.Services;
using DocumentRecognition.Core.Models.Options;
using DocumentRecognition.Core.Models.Results;
using DocumentRecognition.Infrastructure.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocumentRecognition.IntegrationTests;

public sealed class RecognitionFixture : IDisposable
{
    private readonly ServiceProvider _serviceProvider;

    public RecognitionFixture()
    {
        var modelsDirectory = ResolveModelsDirectory();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{OcrSettings.SectionName}:{nameof(OcrSettings.ModelsDir)}"] = modelsDirectory
            })
            .Build();

        var services = new ServiceCollection();
        services.AddApplicationServices(configuration);
        _serviceProvider = services.BuildServiceProvider();
    }

    public async Task<DrawingRecognitionResult> RecognizeAsync(
        string fixtureFileName,
        int dpi = 200,
        bool enableOrientationCorrection = true,
        bool enablePerspectiveCorrection = false)
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", fixtureFileName);

        if (!File.Exists(fixturePath))
            throw new FileNotFoundException($"Fixture not found: {fixturePath}", fixturePath);

        using var scope = _serviceProvider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<DocumentRecognitionService>();
        await using var stream = File.OpenRead(fixturePath);

        return await service.ProcessAsync(stream, new DrawingRecognitionOptions
        {
            Dpi = dpi,
            CleanImage = true,
            EnablePostCorrection = true,
            EnableOrientationCorrection = enableOrientationCorrection,
            EnablePerspectiveCorrection = enablePerspectiveCorrection
        });
    }

    public void Dispose()
    {
        _serviceProvider.Dispose();
    }

    private static string ResolveModelsDirectory()
    {
        var outputModels = Path.Combine(AppContext.BaseDirectory, "OnnxModels");
        var projectModels = FindRepositoryModelsDirectory();

        foreach (var candidate in new[] { outputModels, projectModels })
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate))
                continue;

            var settings = new OcrSettings { ModelsDir = candidate };
            if (settings.Validate().Count == 0)
                return candidate;
        }

        throw new InvalidOperationException(
            "ONNX models not found. Run scripts/Get-OnnxModels.ps1 before running integration tests.");
    }

    private static string? FindRepositoryModelsDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "Shared", "OnnxModels");
            if (Directory.Exists(candidate))
                return candidate;

            directory = directory.Parent;
        }

        return null;
    }
}
