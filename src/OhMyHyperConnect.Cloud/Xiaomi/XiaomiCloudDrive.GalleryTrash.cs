// 独立实现。相册最近删除的首批请求参考 Guyuepp/xiaomi-drive-go 0dac45c（MIT，docs/gallery-notes.md §2.2、8）。
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private const string GalleryTrashPath = "/gallery/deleted_v2";

    private bool GalleryTrashTruncated(JsonElement data)
    {
        if (IsRemovedGalleryEntry(data) || !CanReadTrashEntry(data, gallery: true))
            throw new CloudItemAccessException();

        // 只用 lastPage 提示还有其他项目。syncTag 作为下次 maxTag 的语义尚未确认。
        return !(GalleryFlag(data, "lastPage") ?? throw InvalidResponse());
    }

    private static bool PlainGalleryTrashMetadata(JsonElement entry, string? expectedAlbum = null)
    {
        if (InPrivateAlbum(entry) || IsEncryptedMedia(entry) || PrivateFlag(entry, "isShared") ||
            PrivateFlag(entry, "hideType") || PrivateFlag(entry, "encrypted") || PrivateFlag(entry, "isEncrypted"))
            return false;

        // 普通相册使用数字标识。普通照片也可能带有 shareId，不能据此判断共享相册。
        var album = GalleryAlbumId(entry, expectedAlbum ?? Field(entry, "groupId"));
        return album == null || album.Length is > 0 and <= 128 && album[0] != '0' && album.All(char.IsAsciiDigit);
    }

    private static TrashEntry ReadGalleryTrashEntry(JsonElement row, string name, long size, string? hash)
    {
        var type = Required(row, "type");
        if (Required(row, "status") != "deleted" || type is not ("image" or "video") || size == 0)
            throw InvalidResponse();
        var album = Required(row, "groupId");
        var deleted = ServiceTime(row, "deleteTime") ?? throw InvalidResponse();
        var item = new CloudTrashItem(name, size, DeletedAt: deleted) { IsGalleryVideo = type == "video" };
        return new TrashEntry(item, hash, AlbumId: album);
    }
}
