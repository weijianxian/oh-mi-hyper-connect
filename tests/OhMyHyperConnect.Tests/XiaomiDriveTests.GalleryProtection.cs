using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics.Tracing;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text.Json;
using System.Web;
using OhMyHyperConnect.Cloud;
using OhMyHyperConnect.Core.Cloud;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace OhMyHyperConnect.Tests;

public sealed partial class XiaomiDriveTests
{
    private const string GalleryImageStorage = "/gallery/image/storage";
    private const string GalleryVideoStorage = "/gallery/video/storage";

    [TestMethod]
    [DataRow("url")]
    [DataRow("standardUnpadded")]
    [DataRow("lf")]
    [DataRow("crlf")]
    [DataRow("largeVersion")]
    public async Task GalleryEntireProtectedPageOffersVerificationAndRestoresAllRows(string encoding)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var key = RandomNumberGenerator.GetBytes(32);
        var version = encoding == "largeVersion" ? 4_294_967_297L : 2L;
        var calls = RegisterGalleryVerification(request => GalleryTicket(request, key, version));
        var photos = Enumerable.Range(1, 30).Select(index =>
        {
            var photo = ProtectGalleryFile(Png, key, version, ivPrefix: 0xff);
            var info = new
            {
                appKeyVersion = version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                recordIV = Encode(photo.Iv),
                encryptedRecordKey = Encode(photo.WrappedKey),
                encryptedSha1 = photo.EncryptedSha1
            };
            return new
            {
                id = index, groupId = 1, type = "image", fileName = $"照片{index}.png",
                size = photo.Size, sha1 = photo.Sha1, isEncryptMedia = true, encryptInfo = info
            };
        }).ToArray();
        await VerifyProtectedGalleryPageAsync(drive, photos, calls);

        string Encode(byte[] bytes) => encoding switch
        {
            "standardUnpadded" => Convert.ToBase64String(bytes).TrimEnd('='),
            "lf" => Convert.ToBase64String(bytes) + "\n",
            "crlf" => Convert.ToBase64String(bytes) + "\r\n",
            _ => Base64Url.EncodeToString(bytes)
        };
    }

    [TestMethod]
    public async Task GalleryLargeNumericVersionsUnlockOriginalAndIndependentPreviews()
    {
        const long currentVersion = 4_294_967_298L;
        const long olderVersion = 4_294_967_297L;
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var current = RandomNumberGenerator.GetBytes(32);
        var older = RandomNumberGenerator.GetBytes(32);
        var calls = RegisterGalleryVerification(request => request.TryGetProperty("lastAppKeyVersion", out _)
            ? GalleryTicket(request, older, olderVersion)
            : GalleryTicket(request, current, currentVersion, total: 2), expectedLastAppKeyVersion: currentVersion);
        // 大图缺失时会回退到小图，用不同的图片核对两路结果。
        var smallGif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        var photos = Enumerable.Range(1, 30).Select(index => new
        {
            Id = index == 1 ? FileItem.Id : index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Original = ProtectGalleryFile(Png, current, currentVersion, ivPrefix: 0xff),
            Small = ProtectGalleryFile(smallGif, older, olderVersion, ivPrefix: 0xff),
            Large = ProtectGalleryFile(Png, older, olderVersion, ivPrefix: 0xff)
        }).ToDictionary(photo => photo.Id);
        var rows = photos.Values.Select(photo => new
        {
            id = photo.Id, groupId = 1, type = "image", fileName = $"照片{photo.Id}.png",
            size = photo.Original.Size, sha1 = photo.Original.Sha1, isEncryptMedia = false,
            encryptInfo = Info(photo.Original),
            thumbnailInfo = new { data = GallerySmall, encryptInfo = Info(photo.Small) },
            bigThumbnailInfo = new { data = GalleryLarge, encryptInfo = Info(photo.Large) }
        }).ToArray();
        var page = await VerifyProtectedGalleryPageAsync(drive, rows, calls);
        CollectionAssert.AreEqual(new[] { AccountProtection, KeybagPush, AccountProtection, KeybagVerify,
            AccountProtection, KeybagHistory }, calls);

        foreach (var item in page.Items)
        {
            var photo = photos[item.Id];
            RegisterGalleryThumbnail(photo.Small);
            _routes["/large"] = _ => new() { Content = new ByteArrayContent(photo.Large.Ciphertext) };
            CollectionAssert.AreEqual(smallGif, await drive.GetThumbnailAsync(item, false, default));
            CollectionAssert.AreEqual(Png, await drive.GetThumbnailAsync(item, true, default));
        }
        var original = photos[FileItem.Id].Original;
        RegisterGalleryOriginal(original, encryptInfo: Info(original));
        using var output = new MemoryStream();
        await drive.DownloadGalleryAsync(page.Items.Single(item => item.Id == FileItem.Id), output, default);
        CollectionAssert.AreEqual(Png, output.ToArray());

        static object Info(GalleryFile file) => new
        {
            appKeyVersion = file.Version,
            recordIV = Base64Url.EncodeToString(file.Iv),
            encryptedRecordKey = Base64Url.EncodeToString(file.WrappedKey),
            encryptedSha1 = file.EncryptedSha1
        };
    }

    private async Task<CloudServicePage> VerifyProtectedGalleryPageAsync(XiaomiCloudDrive drive, object[] photos,
        List<string> calls)
    {
        _routes[GalleryMedia] = _ => Data(new { galleries = photos, isLastPage = false });
        var locked = await drive.ListGalleryAsync(false, null, null, default);
        Assert.IsEmpty(locked.Items);
        Assert.AreEqual(30, locked.ProtectedCount);
        Assert.AreEqual(0, locked.InvalidCount);
        Assert.AreEqual(0, locked.UnsupportedGalleryCount);
        Assert.AreEqual("1", locked.NextPage);
        Assert.IsTrue(locked.RequiresVerification);
        Assert.IsTrue(locked.HasLockedGalleryItems);
        Assert.IsEmpty(calls);

        await VerifyGalleryAsync(drive);
        var page = await drive.ListGalleryAsync(false, null, null, default);
        Assert.HasCount(30, page.Items);
        Assert.IsTrue(page.Items.All(item => item.IsProtected));
        Assert.AreEqual(0, page.ProtectedCount);
        Assert.IsFalse(page.RequiresVerification);
        Assert.IsFalse(page.HasLockedGalleryItems);
        Assert.IsFalse(page.HasIntegrityFailure);
        Assert.AreEqual("1", page.NextPage);
        return page;
    }

    [TestMethod]
    [DataRow("flag")]
    [DataRow("open")]
    [DataRow("emptyWithMediaFlag")]
    public async Task GalleryExplicitProtectionMarkersRequireVerifiedStorageBeforeMediaAccess(string marker)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var key = RandomNumberGenerator.GetBytes(32);
        var photo = ProtectGalleryFile(Png, key);
        var calls = RegisterGalleryVerification(request => GalleryTicket(request, key));
        var row = new Dictionary<string, object>
        {
            ["id"] = FileItem.Id, ["groupId"] = "1", ["fileName"] = "照片.png",
            ["type"] = "image", ["size"] = photo.Size, ["sha1"] = photo.Sha1,
            ["thumbnailInfo"] = new { data = GallerySmall }
        };
        switch (marker)
        {
            case "flag": row["encryptInfo"] = true; break;
            case "open": row["e2eeStatus"] = "open"; break;
            case "emptyWithMediaFlag":
                row["isEncryptMedia"] = true;
                row["encryptInfo"] = new { };
                break;
        }
        SetGalleryRows(row);
        var reads = RegisterGalleryOriginal(photo);
        var page = await drive.ListGalleryAsync(false, null, null, default);
        var item = page.Items.Single();
        Assert.IsTrue(item.IsProtected);
        Assert.IsNull(await drive.GetThumbnailAsync(item, false, default));
        Assert.IsEmpty(calls);
        var access = (ICloudMediaAccess)drive;
        await Assert.ThrowsExactlyAsync<CloudVerificationRequiredException>(() =>
            access.VerifyMediaAccessAsync(CloudService.Gallery, item, default));
        Assert.IsEmpty(reads);
        Assert.IsEmpty(calls);
        await VerifyGalleryAsync(drive);
        using var output = new MemoryStream();
        await drive.DownloadGalleryAsync(item, output, default);
        CollectionAssert.AreEqual(Png, output.ToArray());
    }

    [TestMethod]
    public async Task GalleryOnlyPrivateAndUnsupportedRowsKeepVerificationHidden()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var photo = ProtectGalleryFile(Png, RandomNumberGenerator.GetBytes(32));
        var calls = RegisterGalleryVerification(_ => throw new AssertFailedException());
        var rows = Enumerable.Range(1, 30).Select(index =>
        {
            var row = new Dictionary<string, object>
            {
                ["id"] = index, ["type"] = "image", ["fileName"] = "照片.png",
                ["size"] = photo.Size, ["sha1"] = photo.Sha1, ["isEncryptMedia"] = true,
                ["encryptInfo"] = true, ["thumbnailInfo"] = photo.Thumbnail
            };
            switch (index % 10)
            {
                case 0: row["albumId"] = "1000"; break;
                case 1: row["hidden"] = true; break;
                case 2: row["storage"] = new { isPrivate = true }; break;
                case 3: row["storage"] = new { encryptInfo = true }; break;
                case 4: row["storage"] = new { isEncryptMedia = true }; break;
                case 5: row["encryptInfo"] = new { recordIV = "bad" }; break;
                case 6: row["encryptInfo"] = new { appKeyVersion = "-1", recordIV = photo.Iv, encryptedRecordKey = photo.WrappedKey }; break;
                case 7: row["encryptInfo"] = new { appKeyVersion = 2, recordIV = photo.Iv, encryptedRecordKey = photo.WrappedKey[..51] }; break;
                case 8: row.Remove("sha1"); break;
                case 9: row["isEncryptMedia"] = false; break;
            }
            return row;
        }).ToArray();
        _routes[GalleryMedia] = _ => Data(new { galleries = rows, isLastPage = true });
        var page = await drive.ListGalleryAsync(false, null, null, default);
        Assert.IsEmpty(page.Items);
        Assert.AreEqual(30, page.ProtectedCount);
        Assert.AreEqual(15, page.UnsupportedGalleryCount);
        Assert.IsFalse(page.RequiresVerification);
        Assert.IsEmpty(calls);
    }

    [TestMethod]
    public async Task GalleryOffersVerificationForEncryptedCoversAndPreviewsWithoutHidingTheirRows()
    {
        var drive = CreateDrive();
        await using var bridge = new CloudBridge(drive, new WindowsCloudFiles(_directory.FullName),
            new CloudLocationStore(_directory.FullName));
        await bridge.SignInAsync(DisplayAsync, default);
        var library = bridge.Library!;
        var versions = new List<long>();
        library.VerificationChanged += () => versions.Add(library.GetVerificationVersion(CloudService.Gallery));
        var session = await File.ReadAllBytesAsync(SessionPath);
        var key = RandomNumberGenerator.GetBytes(32);
        var cover = ProtectGalleryFile(Png, key);
        var large = ProtectGalleryFile(Png, key);
        var calls = RegisterGalleryVerification(request => GalleryTicket(request, key));
        _routes[GalleryAlbums] = _ => Data(new
        {
            albums = new[] { new { albumId = 7, name = "照片",
                thumbnails = new[] { new { url = GallerySmall, encryptInfo = cover.EncryptInfo } } } },
            isLastPage = true
        });
        SetGalleryRows(new
        {
            groupId = 7, id = 8, type = "image", fileName = "照片.png", size = Png.Length, sha1 = large.Sha1,
            bigThumbnailInfo = new { data = GalleryLarge, isUrl = 1, encryptInfo = large.EncryptInfo }
        });

        var albums = await library.ListAsync(CloudService.Albums, null, null, default);
        var album = albums.Items.Single();
        var gallery = await library.ListAsync(CloudService.Gallery, album.Id, null, default);
        var photo = gallery.Items.Single();
        Assert.IsTrue(albums.RequiresVerification);
        Assert.IsTrue(gallery.RequiresVerification);
        Assert.IsFalse(gallery.HasLockedGalleryItems);
        Assert.IsTrue(library.RequiresGalleryPreviewVerification(photo));
        Assert.IsTrue(library.RequiresGalleryPreviewVerification(album));
        Assert.IsFalse(library.RequiresGalleryPreviewVerification(photo with { }));
        Assert.AreEqual(0, albums.ProtectedCount);
        Assert.AreEqual(0, gallery.ProtectedCount);
        Assert.IsFalse(photo.IsProtected);
        Assert.AreEqual(0L, library.GetVerificationVersion(CloudService.Gallery));
        await Assert.ThrowsExactlyAsync<CloudVerificationRequiredException>(() =>
            library.GetThumbnailAsync(album, false, default));
        await Assert.ThrowsExactlyAsync<CloudVerificationRequiredException>(() =>
            library.GetThumbnailAsync(photo, true, default));
        Assert.IsEmpty(calls);

        await library.RequestVerificationCodeAsync(CloudService.Albums, default);
        await library.VerifyDeviceAsync(CloudService.Albums, "123456".AsMemory(), default);
        var version = library.GetVerificationVersion(CloudService.Gallery);
        Assert.IsTrue(version > 0);
        CollectionAssert.AreEqual(new[] { version }, versions);
        Assert.IsFalse(library.RequiresGalleryPreviewVerification(photo));
        Assert.IsFalse(library.RequiresGalleryPreviewVerification(album));
        Assert.AreEqual(version, library.GetVerificationVersion(CloudService.Albums));
        Assert.AreEqual(0L, library.GetVerificationVersion(CloudService.Notes));
        RegisterGalleryThumbnail(cover);
        _routes["/large"] = _ => new() { Content = new ByteArrayContent(large.Ciphertext) };
        CollectionAssert.AreEqual(Png, await library.GetThumbnailAsync(album, false, default));
        CollectionAssert.AreEqual(Png, await library.GetThumbnailAsync(photo, true, default));
        Assert.IsFalse((await library.ListAsync(CloudService.Albums, null, null, default)).RequiresVerification);
        Assert.IsFalse((await library.ListAsync(CloudService.Gallery, album.Id, null, default)).RequiresVerification);
        CollectionAssert.AreEqual(session, await File.ReadAllBytesAsync(SessionPath));

        _routes[Children] = request => Cookie(request).Contains("offline-service1", StringComparison.Ordinal)
            ? Json(new { code = 401 }) : Empty();
        await drive.CheckRootAsync(default);
        Assert.AreEqual(2, _exchanges);
        Assert.AreEqual(0L, library.GetVerificationVersion(CloudService.Albums));
        CollectionAssert.AreEqual(new[] { version, 0L }, versions);
        Assert.IsTrue(library.RequiresGalleryPreviewVerification(photo));
        await Assert.ThrowsExactlyAsync<CloudVerificationRequiredException>(() =>
            library.GetThumbnailAsync(album, false, default));
        await VerifyGalleryAsync(drive);
        Assert.IsTrue(library.GetVerificationVersion(CloudService.Gallery) > version);
        await bridge.SignOutAsync(default);
        Assert.HasCount(3, versions);
        Assert.IsFalse(library.RequiresGalleryPreviewVerification(photo));
        Assert.AreEqual(0L, library.GetVerificationVersion(CloudService.Gallery));
        Assert.AreEqual(0L, drive.GetVerificationVersion(CloudService.Albums));
    }

    [TestMethod]
    public async Task GalleryRequiresTheSmallPreviewVersionAndIsolatesDamagedThumbnails()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var current = RandomNumberGenerator.GetBytes(32);
        var older = RandomNumberGenerator.GetBytes(32);
        var preview = ProtectGalleryFile(Png, older, version: 1);
        SetGalleryRows(
            new { id = 1, type = "image", fileName = "照片.png", size = Png.Length,
                sha1 = preview.Sha1, thumbnailInfo = preview.Thumbnail },
            new { id = 2, type = "image", fileName = "普通照片.png", size = Png.Length,
                sha1 = preview.Sha1, thumbnailInfo = new { data = GalleryLarge } });
        var includeOlder = false;
        var calls = RegisterGalleryVerification(request => request.TryGetProperty("lastAppKeyVersion", out _)
            ? GalleryTicket(request, older, version: 1)
            : GalleryTicket(request, current, total: includeOlder ? 2 : 1));
        var locked = await drive.ListGalleryAsync(false, null, null, default);
        Assert.HasCount(2, locked.Items);
        Assert.AreEqual(0, locked.ProtectedCount);
        Assert.IsTrue(locked.RequiresVerification);
        Assert.IsEmpty(calls);

        await VerifyGalleryAsync(drive);
        var partial = await drive.ListGalleryAsync(false, null, null, default);
        Assert.IsTrue(partial.RequiresVerification);
        Assert.IsTrue(drive.RequiresGalleryPreviewVerification(locked.Items[0]));
        await Assert.ThrowsExactlyAsync<CloudVerificationRequiredException>(() =>
            drive.GetThumbnailAsync(partial.Items[0], false, default));
        includeOlder = true;
        await VerifyGalleryAsync(drive);
        var page = await drive.ListGalleryAsync(false, null, null, default);
        Assert.IsFalse(page.RequiresVerification);
        Assert.IsFalse(drive.RequiresGalleryPreviewVerification(locked.Items[0]));
        RegisterGalleryThumbnail(preview);
        CollectionAssert.AreEqual(Png, await drive.GetThumbnailAsync(page.Items[0], false, default));
        preview.Ciphertext[0] ^= 1;
        await Assert.ThrowsExactlyAsync<CloudContentIntegrityException>(() =>
            drive.GetThumbnailAsync(page.Items[0], false, default));
        _routes["/large"] = _ => new() { Content = new ByteArrayContent(Png) };
        CollectionAssert.AreEqual(Png, await drive.GetThumbnailAsync(page.Items[1], false, default));
        Assert.AreEqual(2, calls.Count(path => path == KeybagPush));
    }

    [TestMethod]
    [DataRow("isEncryptMedia")]
    [DataRow("encryptInfo")]
    [DataRow("e2eeStatus")]
    [DataRow("missingBlocks")]
    [DataRow("nullManifest")]
    public async Task GalleryOriginalCanFirstDeclareProtectionInTheStorageResponse(string flag)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var key = RandomNumberGenerator.GetBytes(32);
        var original = ProtectGalleryFile(Png, key);
        SetGalleryRows(new { id = FileItem.Id, groupId = 1, type = "image", fileName = "照片.png",
            size = original.Size, sha1 = original.Sha1 });
        var item = (await drive.ListGalleryAsync(false, null, null, default)).Items.Single();
        Assert.IsFalse(item.IsProtected);
        var calls = RegisterGalleryVerification(request => GalleryTicket(request, key));
        var reads = RegisterGalleryOriginal(original);
        _routes[GalleryStorage] = _ => flag switch
        {
            "missingBlocks" => Data(new { encryptInfo = original.EncryptInfo, kss = new { stat = "OK" } }),
            "nullManifest" => Data(new { encryptInfo = original.EncryptInfo, kss = (object?)null }),
            _ => Data(new Dictionary<string, object>
            {
                [flag] = flag == "e2eeStatus" ? "open" : true, ["kss"] = new { }, ["url"] = GalleryLink
            })
        };
        using var output = new MemoryStream();
        await Assert.ThrowsExactlyAsync<CloudVerificationRequiredException>(() =>
            drive.DownloadGalleryAsync(item, output, default));
        Assert.AreEqual(0L, output.Length);
        Assert.IsEmpty(reads);
        Assert.IsEmpty(calls);
        await VerifyGalleryAsync(drive);
        await drive.DownloadGalleryAsync(item, output, default);
        CollectionAssert.AreEqual(Png, output.ToArray());
        CollectionAssert.AreEqual(new[] { "/first", "/last" }, reads);
    }

    [TestMethod]
    public async Task GalleryChecksFlaggedVideoManifestBeforeVerificationAndNeverUsesOrdinaryLinks()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var key = RandomNumberGenerator.GetBytes(32);
        var original = ProtectGalleryFile(RandomNumberGenerator.GetBytes(91), key);
        var calls = RegisterGalleryVerification(request => GalleryTicket(request, key));
        SetGalleryRows(new
        {
            id = FileItem.Id, groupId = 1, type = "video", fileName = "视频.mp4",
            size = original.Size, sha1 = original.Sha1, isEncryptMedia = "1",
            thumbnailInfo = new { data = GallerySmall, isUrl = true }
        });
        var page = await drive.ListGalleryAsync(false, "videos", null, default);
        var item = page.Items.Single();
        Assert.IsTrue(item.IsProtected);
        Assert.IsTrue(item.IsVideo);
        Assert.IsFalse(page.RequiresVerification);
        Assert.IsNull(await drive.GetThumbnailAsync(item, false, default));
        var access = (ICloudMediaAccess)drive;
        Task Check() => access.VerifyMediaAccessAsync(CloudService.Gallery, item, default);
        _routes[GalleryVideoStorage] = _ => Data(new
        {
            encryptInfo = original.EncryptInfo,
            kss = new { blocks = new[] { new { size = original.Size, sha1 = original.Sha1,
                url = "https://example.org/block" } } }
        });
        await Assert.ThrowsExactlyAsync<InvalidDataException>(Check);
        var reads = RegisterGalleryOriginal(original, video: true);
        await Assert.ThrowsExactlyAsync<CloudVerificationRequiredException>(Check);
        Assert.IsEmpty(calls);
        Assert.IsEmpty(reads);
        await VerifyGalleryAsync(drive);
        await Check();
        Assert.IsEmpty(reads);
        using var output = new MemoryStream();
        await drive.DownloadGalleryAsync(item, output, default);
        CollectionAssert.AreEqual(original.Clear, output.ToArray());
        CollectionAssert.AreEqual(new[] { "/first", "/last" }, reads);
    }

    [TestMethod]
    public async Task GallerySkipsUnusablePreviewEnvelopesWithoutPromptingOrLoadingTheirUrls()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var valid = ProtectGalleryFile(Png, RandomNumberGenerator.GetBytes(32));
        var text = valid with { Iv = valid.Iv[..12] };
        var invalid = valid with { EncryptedSha1 = "bad" };
        var noDigest = valid with { EncryptedSha1 = "" };
        SetGalleryRows(
            text.Row("21"),
            invalid.Row("22"),
            new { id = 23, type = "image", size = valid.Size, encryptInfo = valid.EncryptInfo },
            Photo(1, new { data = GallerySmall, encryptInfo = text.EncryptInfo }),
            Photo(2, new { data = GallerySmall, encryptInfo = noDigest.EncryptInfo }),
            Photo(3, new { data = GallerySmall, encryptInfo = valid.EncryptInfo, hidden = true }),
            Photo(4, new { data = GallerySmall, encryptInfo = invalid.EncryptInfo }),
            Photo(5, new { data = "https://example.org/cover", encryptInfo = valid.EncryptInfo }),
            Photo(6, new { data = GallerySmall, size = "unknown", encryptInfo = valid.EncryptInfo }),
            Photo(7, new { data = GallerySmall, isEncryptMedia = "unknown", encryptInfo = valid.EncryptInfo }),
            Photo(8, new { data = GallerySmall, id = 42, encryptInfo = valid.EncryptInfo }),
            Photo(9, new { data = GallerySmall, ownerId = "other", encryptInfo = valid.EncryptInfo }));
        var page = await drive.ListGalleryAsync(false, null, null, default);
        Assert.HasCount(9, page.Items);
        Assert.AreEqual(1, page.InvalidCount);
        Assert.AreEqual(2, page.ProtectedCount);
        Assert.IsFalse(page.RequiresVerification);
        foreach (var item in page.Items) Assert.IsNull(await drive.GetThumbnailAsync(item, false, default));

        object Photo(int id, object thumbnailInfo) =>
            new { id, fileName = "照片.png", size = valid.Size, sha1 = valid.Sha1, type = "image", thumbnailInfo };
    }

    [TestMethod]
    [DataRow(16)]
    [DataRow(24)]
    [DataRow(32)]
    public async Task GalleryVerificationUnlocksIndependentThumbnailAndTwoBlockOriginal(int keySize)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var current = RandomNumberGenerator.GetBytes(32);
        var older = RandomNumberGenerator.GetBytes(32);
        var original = ProtectGalleryFile(Png, current, keySize: keySize);
        var thumbnail = ProtectGalleryFile(Png, older, version: 1, keySize: keySize);
        SetGalleryRows(original.Row(thumbnail: thumbnail.Thumbnail));
        var calls = RegisterGalleryVerification(request => request.TryGetProperty("lastAppKeyVersion", out _)
            ? GalleryTicket(request, older, version: 1)
            : GalleryTicket(request, current, total: 2));

        var locked = await drive.ListGalleryAsync(false, null, null, default);
        Assert.IsEmpty(locked.Items);
        Assert.AreEqual(1, locked.ProtectedCount);
        Assert.IsTrue(locked.RequiresVerification);
        Assert.IsFalse(locked.HasIntegrityFailure);
        Assert.IsEmpty(calls);

        await VerifyGalleryAsync(drive);
        CollectionAssert.AreEqual(new[] { AccountProtection, KeybagPush, AccountProtection, KeybagVerify,
            AccountProtection, KeybagHistory }, calls);
        var unlocked = await drive.ListGalleryAsync(false, null, null, default);
        Assert.AreEqual(0, unlocked.ProtectedCount);
        Assert.IsFalse(unlocked.RequiresVerification);
        Assert.IsFalse(unlocked.HasIntegrityFailure);
        var item = unlocked.Items.Single();
        Assert.IsTrue(item.IsProtected);
        Assert.AreEqual((long)Png.Length, item.Size);
        Assert.AreEqual(original.Sha1, item.Sha1);

        RegisterGalleryThumbnail(thumbnail);
        CollectionAssert.AreEqual(Png, await drive.GetThumbnailAsync(item, false, default));
        var reads = RegisterGalleryOriginal(original);
        using var output = new MemoryStream();
        await drive.DownloadGalleryAsync(item, output, default);
        CollectionAssert.AreEqual(new[] { "/first", "/last" }, reads);
        CollectionAssert.AreEqual(Png, output.ToArray());
        Assert.IsTrue(output.CanWrite);

        _routes[GalleryImageStorage] = _ => Data(new { url = GalleryLink });
        await Assert.ThrowsExactlyAsync<CloudEncryptionException>(() =>
            drive.DownloadGalleryAsync(item, Stream.Null, default));
    }

    [TestMethod]
    [DataRow("url")]
    [DataRow("standardUnpadded")]
    [DataRow("lf")]
    [DataRow("crlf")]
    public async Task GalleryVerificationReadsEncodedTicketAndKeyOnBothPages(string encoding)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var current = RandomNumberGenerator.GetBytes(32);
        var older = RandomNumberGenerator.GetBytes(32);
        // 确保去填充的标准 Base64 含有斜线，不能碰巧被当成 Base64url。
        current[0] = older[0] = 0xff;
        SetGalleryRows(ProtectGalleryFile(Png, current).Row(), ProtectGalleryFile(Png, older, 1).Row("9002"));
        var calls = RegisterGalleryVerification(request => request.TryGetProperty("lastAppKeyVersion", out _)
            ? EncodedGalleryTicket(request, older, 1, 1, "gallery", Encode)
            : EncodedGalleryTicket(request, current, 2, 2, "gallery", Encode));

        await VerifyGalleryAsync(drive);
        var page = await drive.ListGalleryAsync(false, null, null, default);
        Assert.HasCount(2, page.Items);
        Assert.IsFalse(page.RequiresVerification);
        Assert.IsFalse(page.HasIntegrityFailure);
        Assert.AreEqual(KeybagHistory, calls.Last());

        string Encode(byte[] bytes) => encoding switch
        {
            "standardUnpadded" => Convert.ToBase64String(bytes).TrimEnd('='),
            "lf" => Convert.ToBase64String(bytes) + "\n",
            "crlf" => Base64Url.EncodeToString(bytes) + "\r\n",
            _ => Base64Url.EncodeToString(bytes)
        };
    }

    [TestMethod]
    [DataRow(1, null)]
    [DataRow(1, "")]
    [DataRow(2, null)]
    [DataRow(2, "")]
    public async Task GalleryVerificationOnlyNeedsAContinuationForMissingVersions(int total, string? continuation)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var key = RandomNumberGenerator.GetBytes(32);
        var calls = RegisterGalleryVerification(request =>
            EncodedGalleryTicket(request, key, 2, total, "gallery", bytes => Base64Url.EncodeToString(bytes), continuation));

        if (total == 1)
        {
            await VerifyGalleryAsync(drive);
            Assert.IsTrue(drive.GetVerificationVersion(CloudService.Gallery) > 0);
        }
        else
        {
            var error = await Assert.ThrowsExactlyAsync<CloudVerificationException>(() => VerifyGalleryAsync(drive));
            Assert.IsTrue(error.RequiresNewCode);
            Assert.AreEqual(0L, drive.GetVerificationVersion(CloudService.Gallery));
        }
        CollectionAssert.AreEqual(new[] { AccountProtection, KeybagPush, AccountProtection, KeybagVerify }, calls);
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow("mixed", "AppKey", "InvalidData")]
    [DataRow("whitespace", "AppKey", "InvalidData")]
    [DataRow("extraLine", "AppKey", "InvalidData")]
    [DataRow("oversized", "AppKey", "InvalidData")]
    [DataRow("scope", "GrantScope", "InvalidData")]
    [DataRow("aad", "Authenticate", "Cryptography")]
    public async Task GalleryFailedVerificationReportsOnlyTheStageAndRequiresExplicitResend(
        string failure, string stage, string outcome)
    {
        using var listener = new VerificationListener();
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var key = RandomNumberGenerator.GetBytes(32);
        key[0] = key[1] = 0xff;
        var attempts = 0;
        var calls = RegisterGalleryVerification(request => ++attempts == 1
            ? EncodedGalleryTicket(request, key, 2, 1, failure == "scope" ? "micloud" : "gallery", Encode)
            : GalleryTicket(request, key));
        var error = await Assert.ThrowsExactlyAsync<CloudVerificationException>(() => VerifyGalleryAsync(drive));
        Assert.IsTrue(error.RequiresNewCode);
        Assert.AreEqual(0L, drive.GetVerificationVersion(CloudService.Gallery));
        await Assert.ThrowsExactlyAsync<CloudVerificationException>(() =>
            drive.VerifyDeviceAsync(CloudService.Gallery, "123456".AsMemory(), default));
        Assert.HasCount(4, calls);

        await VerifyGalleryAsync(drive);
        Assert.IsTrue(drive.GetVerificationVersion(CloudService.Gallery) > 0);
        Assert.HasCount(8, calls);
        const string sent = "service=Gallery operation=SendCode stage=Publish result=Success";
        CollectionAssert.AreEqual(new[]
        {
            sent, $"service=Gallery operation=SubmitCode stage={stage} result={outcome}",
            "service=Gallery operation=SubmitCode stage=Session result=Rejected",
            sent, "service=Gallery operation=SubmitCode stage=Publish result=Success"
        }, listener.Messages.ToArray());

        string Encode(byte[] bytes)
        {
            if (failure == "aad" && bytes.Length == 16) bytes[^1] ^= 1;
            var encoded = Convert.ToBase64String(bytes);
            if (!ReferenceEquals(bytes, key)) return encoded;
            return failure switch
            {
                "mixed" => "_" + encoded[1..],
                "whitespace" => encoded.Insert(4, "\n"),
                "extraLine" => encoded + "\n\n",
                "oversized" => Convert.ToBase64String(new byte[33]),
                _ => encoded
            };
        }
    }

    private sealed class VerificationListener : EventListener
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<string> Messages = new();

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "OhMyHyperConnect-CloudVerification")
                EnableEvents(source, EventLevel.Informational);
        }

        protected override void OnEventWritten(EventWrittenEventArgs data)
        {
            if (data.EventId == 1 && data.Payload is [string message]) Messages.Enqueue(message);
        }
    }

    [TestMethod]
    [DataRow("empty")]
    [DataRow("oversized")]
    [DataRow("control")]
    [DataRow("invalidType")]
    [DataRow("signingZone")]
    public async Task GalleryRejectsInvalidChallengeBeforeSubmittingCode(string failure)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var calls = RegisterGalleryVerification(_ => throw new AssertFailedException());
        await drive.RequestVerificationCodeAsync(CloudService.Gallery, default);
        object nonce = failure switch
        {
            "empty" => "",
            "oversized" => new string('a', 1025),
            "control" => "part~two\n",
            "invalidType" => new[] { "part~two" },
            _ => "part~two"
        };
        var serverSignZone = failure == "signingZone" ? "101~102" : "101";
        _routes[AccountProtection] = _ => Data(new { e2eeStatus = "open", zone = 101, serverSignZone, nonce });
        var error = await Assert.ThrowsExactlyAsync<CloudVerificationException>(() =>
            drive.VerifyDeviceAsync(CloudService.Gallery, "123456".AsMemory(), default));
        Assert.IsTrue(error.RequiresNewCode);
        Assert.AreEqual(0L, drive.GetVerificationVersion(CloudService.Gallery));
        CollectionAssert.AreEqual(new[] { AccountProtection, KeybagPush }, calls);
    }

    [TestMethod]
    public async Task GalleryWrongCodeKeepsRowsLockedUntilExplicitRetryWithNewChallenge()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var key = RandomNumberGenerator.GetBytes(32);
        SetGalleryRows(ProtectGalleryFile(Png, key).Row());
        var attempts = 0;
        var calls = RegisterGalleryVerification(request => ++attempts == 1
            ? Json(new { code = 14000000 }) : GalleryTicket(request, key));

        await drive.RequestVerificationCodeAsync(CloudService.Gallery, default);
        var error = await Assert.ThrowsExactlyAsync<CloudVerificationException>(() =>
            drive.VerifyDeviceAsync(CloudService.Gallery, "000000".AsMemory(), default));
        Assert.IsFalse(error.RequiresNewCode);
        var locked = await drive.ListGalleryAsync(false, null, null, default);
        Assert.IsTrue(locked.RequiresVerification);
        Assert.IsEmpty(locked.Items);
        await drive.VerifyDeviceAsync(CloudService.Gallery, "123456".AsMemory(), default);
        Assert.IsTrue((await drive.ListGalleryAsync(false, null, null, default)).Items.Single().IsProtected);
        CollectionAssert.AreEqual(new[] { AccountProtection, KeybagPush, AccountProtection, KeybagVerify,
            AccountProtection, KeybagVerify }, calls);
    }

    [TestMethod]
    public async Task GalleryCanceledVerificationDoesNotPublishOrReplayTheReturnedTicket()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var key = RandomNumberGenerator.GetBytes(32);
        SetGalleryRows(ProtectGalleryFile(Png, key).Row());
        using var request = new CancellationTokenSource();
        var calls = RegisterGalleryVerification(payload =>
        {
            var response = GalleryTicket(payload, key);
            request.Cancel();
            return response;
        });
        await drive.RequestVerificationCodeAsync(CloudService.Gallery, default);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            drive.VerifyDeviceAsync(CloudService.Gallery, "123456".AsMemory(), request.Token));
        Assert.AreEqual(0L, drive.GetVerificationVersion(CloudService.Gallery));
        var page = await drive.ListGalleryAsync(false, null, null, default);
        Assert.IsEmpty(page.Items);
        Assert.IsTrue(page.RequiresVerification);
        CollectionAssert.AreEqual(new[] { AccountProtection, KeybagPush, AccountProtection, KeybagVerify }, calls);
    }

    [TestMethod]
    [DataRow("wrongScope")]
    [DataRow("incompleteHistory")]
    public async Task GalleryRejectsInvalidGrantWithoutPublishingAnyVersion(string failure)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var current = RandomNumberGenerator.GetBytes(32);
        var older = RandomNumberGenerator.GetBytes(32);
        SetGalleryRows(ProtectGalleryFile(Png, current).Row(), ProtectGalleryFile(Png, older, 1).Row("9002"));
        var calls = RegisterGalleryVerification(request =>
        {
            if (failure == "wrongScope") return GalleryTicket(request, current, scope: "micloud");
            // 声明三版，但历史回包已经到达版本 1，不能发布取得的两版。
            return request.TryGetProperty("lastAppKeyVersion", out _)
                ? GalleryTicket(request, older, version: 1)
                : GalleryTicket(request, current, total: 3);
        });

        var error = await Assert.ThrowsExactlyAsync<CloudVerificationException>(() => VerifyGalleryAsync(drive));
        Assert.IsTrue(error.RequiresNewCode);
        Assert.AreEqual(failure == "wrongScope" ? KeybagVerify : KeybagHistory, calls.Last());
        var page = await drive.ListGalleryAsync(false, null, null, default);
        Assert.IsTrue(page.RequiresVerification);
        Assert.IsFalse(page.HasIntegrityFailure);
        Assert.AreEqual(2, page.ProtectedCount);
        Assert.IsEmpty(page.Items);
    }

    [TestMethod]
    public async Task GalleryIsolatesBadRecordTagAndCrcFromValidSiblings()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var key = RandomNumberGenerator.GetBytes(32);
        var badTag = ProtectGalleryFile(Png, key, keySize: 16);
        var badCrc = ProtectGalleryFile(Png, key, keySize: 24);
        badTag.WrappedKey[16] ^= 1;
        badCrc.WrappedKey[^1] ^= 1;
        SetGalleryRows(badTag.Row("9002"), ProtectGalleryFile(Png, key).Row(), badCrc.Row("9003"));
        RegisterGalleryVerification(request => GalleryTicket(request, key));
        await VerifyGalleryAsync(drive);

        var page = await drive.ListGalleryAsync(false, null, null, default);
        Assert.AreEqual(FileItem.Id, page.Items.Single().Id);
        Assert.AreEqual(2, page.ProtectedCount);
        Assert.IsTrue(page.HasIntegrityFailure);
        Assert.IsFalse(page.RequiresVerification);
    }

    [TestMethod]
    [DataRow("size", 0)]
    [DataRow("firstBlock", 1)]
    [DataRow("lastBlock", 2)]
    [DataRow("sha1", 2)]
    [DataRow("encryptedSha1", 2)]
    public async Task GalleryChecksManifestBlocksAndBothOriginalDigests(string failure, int expectedReads)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var key = RandomNumberGenerator.GetBytes(32);
        var original = ProtectGalleryFile(Png, key);
        switch (failure)
        {
            case "size": original = original with { Size = Png.Length - 1 }; break;
            case "firstBlock": original.Ciphertext[0] ^= 1; break;
            case "lastBlock": original.Ciphertext[^1] ^= 1; break;
            case "sha1": original = original with { Sha1 = GalleryHash(Content) }; break;
            case "encryptedSha1": original = original with { EncryptedSha1 = GalleryHash(Content) }; break;
            default: throw new ArgumentOutOfRangeException(nameof(failure));
        }
        SetGalleryRows(original.Row());
        RegisterGalleryVerification(request => GalleryTicket(request, key));
        await VerifyGalleryAsync(drive);
        var item = (await drive.ListGalleryAsync(false, null, null, default)).Items.Single();
        var reads = RegisterGalleryOriginal(original);
        using var output = new MemoryStream();
        Task DownloadOriginal() => drive.DownloadGalleryAsync(item, output, default);
        if (failure == "size")
            await Assert.ThrowsExactlyAsync<InvalidDataException>(DownloadOriginal);
        else
            await Assert.ThrowsExactlyAsync<CloudContentIntegrityException>(DownloadOriginal);
        Assert.HasCount(expectedReads, reads);
        if (failure is "size" or "firstBlock") Assert.AreEqual(0L, output.Length);
        if (failure == "lastBlock") CollectionAssert.AreEqual(Png[..16], output.ToArray());
    }

    private static async Task VerifyGalleryAsync(XiaomiCloudDrive drive)
    {
        await drive.RequestVerificationCodeAsync(CloudService.Gallery, default);
        await drive.VerifyDeviceAsync(CloudService.Gallery, "123456".AsMemory(), default);
    }

    private List<string> RegisterGalleryVerification(Func<JsonElement, HttpResponseMessage> reply,
        long expectedLastAppKeyVersion = 2)
    {
        var calls = new List<string>();
        var publicKeys = new HashSet<string>(StringComparer.Ordinal);
        string? nonce = null;
        _routes[AccountProtection] = request =>
        {
            var uri = request.RequestUri!;
            var query = HttpUtility.ParseQueryString(uri.Query);
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual("i.mi.com", uri.Authority);
            Assert.AreEqual($"userId={Account}; serviceToken=offline-service{_exchanges}", Cookie(request));
            Assert.AreEqual("2", query["hsid"]);
            Assert.AreEqual("micloud", query["appId"]);
            Assert.IsTrue(long.TryParse(query["ts"], out _));
            calls.Add(AccountProtection);
            // 与云相册的复合挑战格式一致。首次提交和历史版本请求均须原样回传。
            nonce = $"{calls.Count:D13}~{new string('a', 43)}";
            return Data(new { e2eeStatus = "open", zone = 101, serverSignZone = 101, nonce });
        };
        _routes[KeybagPush] = Post;
        _routes[KeybagVerify] = Post;
        _routes[KeybagHistory] = Post;
        return calls;

        HttpResponseMessage Post(HttpRequestMessage request)
        {
            var uri = request.RequestUri!;
            var token = $"offline-service{_exchanges}";
            Assert.AreEqual("https://i.mi.com" + uri.AbsolutePath, uri.AbsoluteUri);
            Assert.AreEqual($"userId={Account}; serviceToken={token}", Cookie(request));
            Assert.AreEqual("https://i.mi.com", request.Headers.GetValues("Origin").Single());
            Assert.AreEqual("https://i.mi.com/gallery/h5", request.Headers.Referrer?.AbsoluteUri);
            using var reader = new StreamReader(request.Content!.ReadAsStream());
            var form = HttpUtility.ParseQueryString(reader.ReadToEnd());
            Assert.AreEqual(2, form.Count);
            Assert.AreEqual(token, form["serviceToken"]);
            var payload = JsonElement.Parse(form["data"]!);
            Assert.AreEqual(2, payload.GetProperty("hsid").GetInt32());
            Assert.IsNotNull(nonce);
            var challenge = nonce;
            nonce = null;
            calls.Add(uri.AbsolutePath);
            if (uri.AbsolutePath == KeybagPush)
            {
                Assert.AreEqual("web", payload.GetProperty("from").GetString());
                return Data(new { });
            }
            Assert.AreEqual(challenge, payload.GetProperty("nonce").GetString());
            Assert.AreEqual("gallery", payload.GetProperty("nameSpace").GetString());
            Assert.AreEqual("micloud", payload.GetProperty("appId").GetString());
            Assert.AreEqual("SHA1", payload.GetProperty("shaType").GetString());
            Assert.IsTrue(publicKeys.Add(payload.GetProperty("tpubString").GetString()!));
            var history = uri.AbsolutePath == KeybagHistory;
            Assert.AreEqual(history, payload.TryGetProperty("lastAppKeyVersion", out var version));
            if (history)
            {
                Assert.AreEqual(JsonValueKind.Number, version.ValueKind);
                Assert.AreEqual(expectedLastAppKeyVersion, version.GetInt64());
            }
            var ticket = payload.GetProperty(history ? "clientTokenTicket" : "clientTicket").GetString()!.Split('~');
            Assert.HasCount(5, ticket);
            Assert.AreEqual("101", ticket[0]);
            Assert.IsFalse(payload.TryGetProperty("captchaCode", out _));
            Assert.IsFalse(payload.TryGetProperty("encryptToken", out _));
            return reply(payload);
        }
    }

    // 仅用此次请求公开的临时公钥封装合成响应，验证码票据由客户端自行生成。
    private static HttpResponseMessage GalleryTicket(JsonElement request, byte[] key, long version = 2,
        int total = 1, string scope = "gallery") =>
        EncodedGalleryTicket(request, key, version, total, scope, Convert.ToBase64String);

    private static HttpResponseMessage EncodedGalleryTicket(JsonElement request, byte[] key, long version,
        int total, string scope, Func<byte[], string> encode, string? continuation = "offline-continuation")
    {
        using var client = RSA.Create();
        client.ImportFromPem(request.GetProperty("tpubString").GetString()!);
        Assert.AreEqual(2048, client.KeySize);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            userId = Account, nameSpace = scope, appId = "micloud", encryptToken = continuation,
            appKey = new[] { new { appKeyVersion = version, appKey = encode(key) } }
        });
        var ephemeral = RandomNumberGenerator.GetBytes(32);
        var iv = RandomNumberGenerator.GetBytes(12);
        var aad = RandomNumberGenerator.GetBytes(16);
        var history = request.TryGetProperty("clientTokenTicket", out _);
        // 服务端样本用系统 AES-GCM 生成，独立核对客户端实现。
        using var aes = new AesGcm(ephemeral, 16);
        var packet = new byte[payload.Length + 16];
        aes.Encrypt(iv, payload, packet.AsSpan(0, payload.Length), packet.AsSpan(payload.Length), aad);
        return Data(new Dictionary<string, object>
        {
            ["nameSpace"] = "gallery",
            ["totalAppKeyCnt"] = total,
            ["tephemeralKey"] = encode(client.Encrypt(ephemeral, RSAEncryptionPadding.OaepSHA1)),
            ["ephemeralKeyIv"] = encode(iv),
            ["ephemeralKeyAad"] = encode(aad),
            [history ? "appkeyTicket" : "tokenAppkeyTicket"] = encode(packet)
        });
    }

    private static byte[] GalleryGcm(byte[] key, byte[] iv, byte[] clear, byte[]? aad = null)
    {
        var cipher = new GcmBlockCipher(AesUtilities.CreateEngine());
        cipher.Init(true, new AeadParameters(new KeyParameter(key), 128, iv, aad));
        var packet = new byte[clear.Length + 16];
        var written = cipher.ProcessBytes(clear, packet);
        written += cipher.DoFinal(packet.AsSpan(written));
        Assert.AreEqual(packet.Length, written);
        return packet;
    }

    private static string GalleryHash(byte[] bytes) => Convert.ToHexStringLower(SHA1.HashData(bytes));

    private sealed record GalleryFile(byte[] Clear, byte[] Ciphertext, byte[] Iv, byte[] WrappedKey, long Version)
    {
        internal int Size { get; init; } = Clear.Length;
        internal string Sha1 { get; init; } = GalleryHash(Clear);
        internal string EncryptedSha1 { get; init; } = GalleryHash(Ciphertext);
        internal object EncryptInfo => new
        {
            appKeyVersion = Version, recordIV = Iv, encryptedRecordKey = WrappedKey, encryptedSha1 = EncryptedSha1
        };
        internal object Thumbnail => new
        {
            isUrl = true, data = GallerySmall, size = Size, sha1 = Sha1, encryptInfo = EncryptInfo
        };
        internal object Row(string? id = null, object? thumbnail = null) => new
        {
            id = id ?? FileItem.Id, groupId = "1", fileName = "照片.png", type = "image",
            size = Size, sha1 = Sha1, encryptInfo = EncryptInfo, thumbnailInfo = thumbnail
        };
    }

    private static GalleryFile ProtectGalleryFile(byte[] clear, byte[] appKey, long version = 2, byte? ivPrefix = null,
        int keySize = 32)
    {
        var iv = RandomNumberGenerator.GetBytes(16);
        if (ivPrefix.HasValue) iv[0] = ivPrefix.Value;
        var recordKey = RandomNumberGenerator.GetBytes(keySize);
        var sealedKey = GalleryGcm(appKey, iv, recordKey);
        var wrapped = new byte[sealedKey.Length + sizeof(uint)];
        sealedKey.CopyTo(wrapped, 0);
        BinaryPrimitives.WriteUInt32BigEndian(wrapped.AsSpan(sealedKey.Length), Crc32.HashToUInt32(recordKey));
        var ctr = new BufferedBlockCipher(new SicBlockCipher(AesUtilities.CreateEngine()));
        ctr.Init(true, new ParametersWithIV(new KeyParameter(recordKey), iv));
        var encrypted = new byte[clear.Length];
        Assert.AreEqual(clear.Length, ctr.DoFinal(clear, encrypted));
        return new GalleryFile(clear, encrypted, iv, wrapped, version);
    }

    private void SetGalleryRows(params object[] rows) =>
        _routes[GalleryMedia] = _ => Data(new { galleries = rows, isLastPage = true });

    private void RegisterGalleryThumbnail(GalleryFile thumbnail) =>
        _routes["/small"] = request =>
        {
            Assert.AreEqual(GallerySmall, request.RequestUri!.AbsoluteUri);
            return new() { Content = new ByteArrayContent(thumbnail.Ciphertext) };
        };

    private List<string> RegisterGalleryOriginal(GalleryFile original, bool video = false, object? encryptInfo = null)
    {
        var reads = new List<string>();
        var storageKey = RandomNumberGenerator.GetBytes(16);
        var blocks = new[] { Block("/first", ..16), Block("/last", 16..) };
        _routes[GalleryStorage] = _ => throw new AssertFailedException("受保护原件禁止回退到普通下载。");
        _routes[video ? GalleryVideoStorage : GalleryImageStorage] = request =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.AreEqual(FileItem.Id, query["id"]);
            Assert.IsNull(query["callBack"]);
            return Data(new
            {
                id = FileItem.Id, groupId = "1", type = video ? "video" : "image",
                size = original.Size, sha1 = original.Sha1,
                encryptInfo = encryptInfo ?? original.EncryptInfo,
                kss = new { stat = "OK", secure_key = Convert.ToHexString(storageKey), blocks }
            });
        };
        return reads;

        object Block(string path, Range range)
        {
            // 内容层先连续加密整份原件，存储层在每一块重新初始化。
            var clear = original.Clear[range];
            var body = original.Ciphertext[range];
            var rc4 = new RC4Engine();
            rc4.Init(true, new KeyParameter(storageKey));
            rc4.ProcessBytes(body, body);
            var url = "https://files.xiaomi.net" + path;
            _routes[path] = request =>
            {
                Assert.AreEqual(HttpMethod.Get, request.Method);
                Assert.AreEqual(url, request.RequestUri!.AbsoluteUri);
                reads.Add(path);
                return new() { Content = new ByteArrayContent(body) };
            };
            return new { url, size = clear.Length, sha1 = GalleryHash(clear) };
        }
    }
}
