// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows.Media.Imaging;
using Ecl.App.Services;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.Auth;
using Ecl.Core.Localization;
using Xunit;

namespace Ecl.App.Tests.Home;

/// <summary>ADR 0070 的原生 2D 皮肤展示，以及账户外观状态到界面占位说明的映射。</summary>
public sealed class AccountPresentationTests
{
    [Fact]
    public void LoaderCropsFaceAndCompositesHatOverlayFromModernSkin()
    {
        var png = TestSkinPng.Create(64, 64, (x, y, pixel) =>
        {
            // 面部 (8..15, 8..15)：第一个像素红，第二个像素绿。
            if (x is 8 or 9 && y == 8)
            {
                pixel[0] = x == 8 ? (byte)220 : (byte)20;
                pixel[1] = x == 8 ? (byte)20 : (byte)200;
                pixel[2] = 10;
                pixel[3] = 255;
            }

            // 帽子层 (40..47, 8..15)：只覆盖第一个面部像素，应叠在红色之上。
            if (x == 40 && y == 8)
            {
                pixel[0] = 15;
                pixel[1] = 30;
                pixel[2] = 230;
                pixel[3] = 255;
            }
        });
        var loader = new AccountSkinImageLoader();

        var bitmap = Assert.IsAssignableFrom<BitmapSource>(loader.Load(png));
        var pixels = new byte[8 * 8 * 4];
        bitmap.CopyPixels(pixels, 8 * 4, 0);

        Assert.True(bitmap.IsFrozen);
        Assert.Equal(8, bitmap.PixelWidth);
        Assert.Equal(8, bitmap.PixelHeight);
        Assert.Equal((byte)230, pixels[0]);
        Assert.Equal((byte)30, pixels[1]);
        Assert.Equal((byte)15, pixels[2]);
        Assert.Equal((byte)255, pixels[3]);
        Assert.Equal((byte)10, pixels[4]);
        Assert.Equal((byte)200, pixels[5]);
        Assert.Equal((byte)20, pixels[6]);
    }

    [Fact]
    public void LoaderAcceptsLegacySkinAndRejectsInvalidResourcesInsteadOfInventingAnAvatar()
    {
        var loader = new AccountSkinImageLoader();
        var legacy = TestSkinPng.Create(64, 32, (_, _, pixel) =>
        {
            pixel[0] = 10;
            pixel[1] = 20;
            pixel[2] = 30;
            pixel[3] = 255;
        });

        Assert.IsAssignableFrom<BitmapSource>(loader.Load(legacy));
        Assert.Null(loader.Load(TestSkinPng.Create(32, 32)));
        Assert.Null(loader.Load([137, 80, 78, 71, 1, 2, 3]));
    }

    [Fact]
    public void LoaderSupportsHdSkinAndScalesFaceAndHatCrop()
    {
        var hdPng = TestSkinPng.Create(128, 128, (x, y, pixel) =>
        {
            if (x == 16 && y == 16)
            {
                pixel[0] = 200;
                pixel[1] = 10;
                pixel[2] = 10;
                pixel[3] = 255;
            }

            if (x == 80 && y == 16)
            {
                pixel[0] = 10;
                pixel[1] = 20;
                pixel[2] = 220;
                pixel[3] = 255;
            }
        });
        var loader = new AccountSkinImageLoader();

        var face = Assert.IsAssignableFrom<BitmapSource>(loader.Load(hdPng));
        Assert.Equal(16, face.PixelWidth);
        Assert.Equal(16, face.PixelHeight);

        var pixels = new byte[16 * 16 * 4];
        face.CopyPixels(pixels, 16 * 4, 0);
        Assert.Equal((byte)220, pixels[0]);
        Assert.Equal((byte)20, pixels[1]);
        Assert.Equal((byte)10, pixels[2]);
        Assert.Equal((byte)255, pixels[3]);

        var full = Assert.IsAssignableFrom<BitmapSource>(loader.LoadFullSkin(hdPng));
        Assert.Equal(128, full.PixelWidth);
        Assert.Equal(128, full.PixelHeight);
    }

    [Fact]
    public void OfflineAccountUsesQuestionMarkWithExplicitReason()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var account = new Account
        {
            Id = "offline",
            Type = AccountType.Offline,
            Name = "LocalPlayer",
            Uuid = "00000000-0000-0000-0000-000000000001",
        };
        var item = new AccountItemViewModel(account, isDefault: true, localizer);

        Assert.Equal(AccountAppearanceState.Loading, item.AppearanceState);
        Assert.Contains("正在读取", item.AvatarHint, StringComparison.Ordinal);
        Assert.False(item.HasSkinImage);

        item.ApplyAppearance(
            AccountAppearance.Unavailable(AccountAppearanceSource.Offline, "appearance.offline"),
            image: null,
            localizer);

        Assert.Equal(AccountAppearanceState.Unavailable, item.AppearanceState);
        Assert.Null(item.SkinImage);
        Assert.False(item.HasSkinImage);
        Assert.Equal("?", item.AvatarPlaceholder);
        Assert.Contains("离线账户", item.AvatarHint, StringComparison.Ordinal);
        Assert.Equal("离线账户没有上游皮肤。", item.AvatarHint);
        Assert.DoesNotContain("问号", item.AvatarHint, StringComparison.Ordinal);
    }

    [Fact]
    public void AvailableAppearanceExposesCurrentSkinAndFailureFallsBackToPlaceholder()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var account = new Account
        {
            Id = "ms",
            Type = AccountType.Microsoft,
            Name = "SkinPlayer",
            Uuid = "00000000-0000-0000-0000-000000000002",
        };
        var item = new AccountItemViewModel(account, isDefault: true, localizer);
        var png = TestSkinPng.Create(64, 64);
        var image = new AccountSkinImageLoader().Load(png);
        Assert.NotNull(image);

        item.ApplyAppearance(
            AccountAppearance.Available(AccountAppearanceSource.Microsoft, png, AccountSkinModel.Classic),
            image,
            localizer);

        Assert.Equal(AccountAppearanceState.Available, item.AppearanceState);
        Assert.Same(image, item.SkinImage);
        Assert.True(item.HasSkinImage);
        Assert.Contains("2D", item.AvatarHint, StringComparison.Ordinal);

        item.ApplyAppearance(
            AccountAppearance.Failed(AccountAppearanceSource.Microsoft, "appearance.read_failed"),
            image: null,
            localizer);

        Assert.Equal(AccountAppearanceState.Failed, item.AppearanceState);
        Assert.Null(item.SkinImage);
        Assert.False(item.HasSkinImage);
        Assert.Equal("暂时无法读取当前皮肤。", item.AvatarHint);
        Assert.DoesNotContain("问号", item.AvatarHint, StringComparison.Ordinal);
    }
}
