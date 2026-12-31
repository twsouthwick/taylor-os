using TayOs.Cards;
using TayOs.Images;
using Xunit;

namespace TayOs.Photos.Tests;

[Trait("Category", "Unit")]
public sealed class PhotosOnThisDayCardTests
{
    private const string Beach = "6f1c2f0e-2b7d-4b8e-9a3c-1d2e3f4a5b6c";
    private const string Lake = "0b5f7a90-6f0c-4f5b-8f1e-2c3d4e5f6a7b";
    private const string Hill = "1a2b3c4d-1111-4111-8111-111111111111";

    [Fact]
    public async Task TheCardShowsThumbnailsPerYearThroughPrivateImageReferencesThatOpenInTheProvider()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        owner.Store.Seed("immich", PhotosTestHost.Today,
            new PhotoMemory(2025, [new(Beach, "1QcSHQRnh493V4dI"), new(Lake)]), new PhotoMemory(2019, [new(Hill)]));

        // Act
        var card = await owner.CardAsync();

        // Assert
        Assert.NotNull(card);
        Assert.Equal(["**On this day**", "**1 year ago** · 2025", "**7 years ago** · 2019"],
            card.Body.OfType<TextBlock>().Select(text => text.Text));
        var images = Images(card);
        Assert.Equal(
            [
                new AccountImageReference("immich", new ImageRef(Beach, ImageVariant.Thumbnail, "1QcSHQRnh493V4dI"), "Photo from December 30, 2025"),
                new AccountImageReference("immich", new ImageRef(Lake), "Photo from December 30, 2025"),
                new AccountImageReference("immich", new ImageRef(Hill), "Photo from December 30, 2019"),
            ],
            images.Select(image => image.Source));
        Assert.All(images, image => Assert.Equal(ImageSize.Medium, image.Size));
        Assert.Equal([$"https://photos.example.test/photos/{Beach}", $"https://photos.example.test/photos/{Lake}",
            $"https://photos.example.test/photos/{Hill}"], images.Select(image => image.SelectAction!.Url.AbsoluteUri));
        Assert.All(images, image => Assert.Equal("Open in Synthetic photos", image.SelectAction!.Title));
        Assert.NotNull(CardWriter.Save(card).Images);
    }

    [Fact]
    public async Task AServerWithoutHttpsLinksStillShowsItsThumbnails()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        host.Server.LinkBase = null;
        owner.Store.Seed("immich", PhotosTestHost.Today, new PhotoMemory(2024, [new(Beach)]));

        // Act
        var card = await owner.CardAsync();

        // Assert
        var image = Assert.Single(Images(card!));
        Assert.Equal(Beach, image.Source!.Image.Key);
        Assert.Null(image.SelectAction);
    }

    [Fact]
    public async Task TheCardRendersNothingWithoutMemoriesForToday()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich", "other");
        owner.Store.Seed("immich", PhotosTestHost.Today.AddDays(-1), new PhotoMemory(2024, [new(Beach)]));
        owner.Store.Seed("other", PhotosTestHost.Today);

        // Act
        var card = await owner.CardAsync();

        // Assert
        Assert.Null(card);
    }

    [Fact]
    public async Task TheCardRendersNothingWithoutAPhotosSource()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync();

        // Act
        var card = await owner.CardAsync();

        // Assert
        Assert.Null(card);
    }

    [Fact]
    public async Task ARevokedGrantHidesTheAccountsSavedMemories()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich", "family");
        owner.Store.Seed("immich", PhotosTestHost.Today, new PhotoMemory(2024, [new(Beach)]));
        owner.Store.Seed("family", PhotosTestHost.Today, new PhotoMemory(2023, [new(Lake)]));

        // Act
        owner.RevokePhotos("immich");
        var narrowed = await owner.CardAsync();
        owner.Store.Disconnect("family");
        var removed = await owner.CardAsync();

        // Assert
        Assert.Equal(["family"], Images(narrowed!).Select(image => image.Source!.AccountAlias));
        Assert.Null(removed);
    }

    private static List<AccountImage> Images(Card card)
    {
        var images = new List<AccountImage>();
        Collect(card.Body);
        return images;

        void Collect(IEnumerable<CardElement> elements)
        {
            foreach (var element in elements)
            {
                switch (element)
                {
                    case AccountImage image:
                        images.Add(image);
                        break;
                    case ColumnSet columns:
                        foreach (var column in columns.Columns)
                            Collect(column.Items);
                        break;
                }
            }
        }
    }
}
