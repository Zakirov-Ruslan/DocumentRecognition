using DocumentRecognition.Core.Enums;
using DocumentRecognition.Core.Models;
using DocumentRecognition.Core.Models.Results;
using Xunit;

namespace DocumentRecognition.IntegrationTests;

public sealed class DrawingRecognitionE2ETests : IClassFixture<RecognitionFixture>
{
    private static readonly string[] ExpectedSignatureNames =
    {
        "Петров",
        "Иванов",
        "Сидоров",
        "Смирнов",
        "Волков"
    };

    private static readonly DateTime?[] ExpectedSignatureDates =
    {
        new DateTime(2025, 2, 1),
        new DateTime(2025, 2, 2),
        new DateTime(2025, 2, 3),
        new DateTime(2025, 2, 4),
        new DateTime(2025, 2, 5)
    };

    private readonly RecognitionFixture _fixture;

    public DrawingRecognitionE2ETests(RecognitionFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task IdealPng_RecognizesTitleBlockAndTechnicalRequirements()
    {
        var result = await _fixture.RecognizeAsync("ideal.png");

        AssertCoreTitleBlock(result);
        AssertTechnicalRequirements(result);
        Assert.Equal(1654, result.ImageWidth);
        Assert.Equal(2339, result.ImageHeight);
        Assert.InRange(result.Dpi, 180, 220);
        Assert.NotEmpty(result.DebugImage);
        Assert.NotEmpty(result.Regions);
    }

    [Fact]
    public async Task Rotated90Png_IsOrientationCorrected()
    {
        var result = await _fixture.RecognizeAsync("rotated90.png");

        AssertCoreTitleBlock(result);
        AssertTechnicalRequirements(result);
        Assert.Equal(1654, result.ImageWidth);
        Assert.Equal(2339, result.ImageHeight);
        Assert.InRange(result.Dpi, 180, 220);
    }

    [Fact]
    public async Task DetailDrawing_HasGeneralRoughnessAndAdditionalGraphsBoxes()
    {
        var result = await _fixture.RecognizeAsync("ideal.png");

        var roughness = AssertLayoutRegion(result, "general_roughness");
        var additionalGraphs = AssertLayoutRegion(result, "additional_graphs_left");

        // Символ шероховатости — в правом верхнем углу чертежа.
        Assert.True(roughness.X > result.ImageWidth * 0.6);
        Assert.True(roughness.Y < result.ImageHeight * 0.15);

        // Дополнительные графы — вертикальная полоса вдоль левого края листа.
        Assert.True(additionalGraphs.X < result.ImageWidth * 0.15);
        Assert.True(additionalGraphs.Height > result.ImageHeight * 0.7);
    }

    [Fact]
    public async Task PerspectivePng_RecognizesCoreTitleBlockFields()
    {
        var result = await _fixture.RecognizeAsync("perspective.png");

        AssertPerspectiveDrawing(result);
        Assert.Equal(1900, result.ImageWidth);
        Assert.Equal(2650, result.ImageHeight);
        Assert.InRange(result.Dpi, 180, 230);
    }

    [Fact]
    public async Task PerspectivePng_WithPerspectiveCorrection_RecognizesCoreTitleBlockFields()
    {
        var result = await _fixture.RecognizeAsync("perspective.png", enablePerspectiveCorrection: true);

        AssertPerspectiveDrawing(result);
        // Коррекция перспективы сохраняет размеры обработанного изображения,
        // поэтому координаты остаются в той же системе отсчёта.
        Assert.Equal(1900, result.ImageWidth);
        Assert.Equal(2650, result.ImageHeight);
        // После выпрямления ширина основной надписи в пикселях оценивается точнее,
        // поэтому оценка DPI выше, чем на исходном перспективном изображении.
        Assert.InRange(result.Dpi, 200, 260);
    }

    private static void AssertPerspectiveDrawing(DrawingRecognitionResult result)
    {
        var titleBlock = result.TitleBlock;

        Assert.Contains("АБВГ.123456.001", titleBlock.Designation);
        Assert.Equal("Корпус", titleBlock.Name);
        Assert.Equal("1,25", titleBlock.Mass);
        Assert.Equal("1:2", titleBlock.Scale);
        Assert.Contains("Сталь 45", titleBlock.Material);
        Assert.Contains("1050-2013", titleBlock.Material);
        Assert.NotNull(titleBlock.Signatures);
        Assert.True(titleBlock.Signatures.Count >= 4);

        foreach (var expectedName in new[] { "Иванов", "Сидоров", "Смирнов", "Волков" })
            Assert.Contains(titleBlock.Signatures, signature => signature.Name == expectedName);

        Assert.Contains(titleBlock.Signatures, signature => signature.Date.HasValue);
        AssertTechnicalRequirements(result);
    }

    [Fact]
    public async Task IdealPdf_RecognizesAtRequestedDpi()
    {
        var result = await _fixture.RecognizeAsync("ideal.pdf", dpi: 200);

        AssertCoreTitleBlock(result);
        AssertTechnicalRequirements(result);
        Assert.Equal(200, result.Dpi);
        Assert.Equal(1654, result.ImageWidth);
        Assert.Equal(2339, result.ImageHeight);
    }

    private static void AssertCoreTitleBlock(DrawingRecognitionResult result)
    {
        var titleBlock = result.TitleBlock;

        Assert.Equal("АБВГ.123456.001", titleBlock.Designation);
        Assert.Equal("Корпус", titleBlock.Name);
        Assert.Equal("1,25", titleBlock.Mass);
        Assert.Equal("1:2", titleBlock.Scale);
        Assert.Equal("Сталь 45 ГОСТ 1050-2013", titleBlock.Material);
        Assert.NotNull(titleBlock.Signatures);
        Assert.Equal(ExpectedSignatureNames, titleBlock.Signatures.Select(signature => signature.Name).ToArray());
        Assert.Equal(ExpectedSignatureDates, titleBlock.Signatures.Select(signature => signature.Date).ToArray());
    }

    private static PixelBox AssertLayoutRegion(DrawingRecognitionResult result, string label)
    {
        var region = result.Regions.SingleOrDefault(
            candidate => candidate.Kind == RecognitionRegionKind.LayoutBlock && candidate.Label == label);

        Assert.NotNull(region);
        Assert.False(region!.Box.IsEmpty);
        return region.Box;
    }

    private static void AssertTechnicalRequirements(DrawingRecognitionResult result)
    {
        var text = string.Join("\n", result.TechnicalRequirements ?? Array.Empty<string>());

        Assert.Contains("30893.1-2002", text);
        Assert.Contains("Покрытие", text);
        Assert.Contains("Острые кромки", text);
        Assert.Contains("Маркировать", text);
        Assert.Contains("92-0594-2006", text);
    }
}
