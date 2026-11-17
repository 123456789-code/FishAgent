using System.Security.Cryptography;
using System.Text.Json;

namespace FishAgent;

// 验证并保存本机聊天图片，为网页和模型提供图像数据。
internal static class LocalImages {
	internal const int MaxBytes = 8 * 1024 * 1024;
	// 携带客户端上传的文件名和原始字节。
	internal record Upload(string Name,byte[] Bytes,long? Size=null);
	// 保存图片的内容哈希、显示名称和媒体类型。
	internal record Picture(string Key,string Name,string Mime);

	// 从文件头识别支持的图片格式。
	internal static string? Mime(ReadOnlySpan<byte> data) {
		if (data.StartsWith(new byte[]{137,80,78,71,13,10,26,10})) return "image/png";
		if (data.StartsWith(new byte[]{255,216,255})) return "image/jpeg";
		if (data.StartsWith("RIFF"u8) && data.Length>=12 && data[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
		if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) return "image/gif";
		return null;
	}
	// 验证上传内容并计算可用于去重的图片标识。
	internal static Picture Describe(Upload upload) {
		if (upload.Bytes == null || upload.Bytes.Length is 0 or > MaxBytes || Mime(upload.Bytes) is not {} mime)
			throw new ArgumentException("请选择 PNG、JPEG、WebP 或 GIF 图片。");
		var key = Convert.ToHexString(SHA256.HashData(upload.Bytes));
		var name = Path.GetFileName(upload.Name??"图片");
		return new Picture(key,name.Length>160?name[..160]:name,mime);
	}
	// 校验图片标识并定位本机缓存文件。
	internal static string PathFor(string state,string key) {
		if (key.Length!=64 || !key.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid image ID");
		return Path.Combine(state,"local-images",key.ToUpperInvariant());
	}
	// 按内容哈希保存图片，允许重复或并发上传。
	internal static async Task SaveAsync(string state,Picture picture,byte[] bytes,CancellationToken stop) {
		var path = PathFor(state,picture.Key);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		if (File.Exists(path)) {
			using var existing=File.OpenRead(path);
			if(existing.Length!=bytes.LongLength || Convert.ToHexString(await SHA256.HashDataAsync(existing,stop))!=picture.Key)throw new IOException("已缓存的图片内容不完整");
			return;
		}
		var temp = path+"."+Guid.NewGuid().ToString("N")+".tmp";
		try {
			await File.WriteAllBytesAsync(temp,bytes,stop);
			try {File.Move(temp,path);} catch(IOException) when(File.Exists(path)) {}
		} finally {File.Delete(temp);}
	}
	// 从本机主人消息中提取图片描述。
	internal static Picture[] For(Observation item) => item.Source.Module == "local-chat" &&
		item.Payload.TryGetProperty("images",out var images) ? images.Deserialize<Picture[]>()??[] : [];
	// 把本轮图片读入模型的多模态输入。
	internal static async Task AddPartsAsync(List<object> parts,Observation item,string state,CancellationToken stop) {
		foreach(var image in For(item)) {
			var bytes=await File.ReadAllBytesAsync(PathFor(state,image.Key),stop);
			parts.Add(new {type="image",mimeType=image.Mime,data=Convert.ToBase64String(bytes)});
		}
	}
}
