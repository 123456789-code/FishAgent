using System.Text.Json;

namespace FishAgent;

// 负责日志文件的原子替换及共享读取。
internal static class Disk {
	// 先写临时 JSON 文件，再替换目标文件。
	internal static async Task WriteAsync<T>(string path, T value, CancellationToken stop = default) {
		var temp = $"{path}.{Guid.NewGuid():N}.tmp";
		try {
			await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(value), stop);
			await MoveAsync(temp, path, true, stop);
		} finally {
			File.Delete(temp);
		}
	}
	// 移动文件，遇到短暂的占用或权限冲突时重试。
	internal static async Task MoveAsync(string from, string to, bool replace, CancellationToken stop) {
		for (int attempt = 0; ; attempt++) {
			stop.ThrowIfCancellationRequested();
			try { File.Move(from, to, replace); return; }
			catch (IOException error) when (attempt < 8 && (error.HResult & 0xffff) is 5 or 32 or 33) { }
			catch (UnauthorizedAccessException) when (attempt < 8) { }
			await Task.Delay(Math.Min(250, 15 << attempt), stop);
		}
	}

	// 读取可被并发归档的回执，文件缺失时返回空值。
	internal static async Task<Entry?> ReadReceiptAsync(string path, CancellationToken stop) {
		try {
			await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
			return await JsonSerializer.DeserializeAsync<Entry>(stream, cancellationToken: stop);
		} catch (FileNotFoundException) { return null; }
		catch (DirectoryNotFoundException) { return null; }
	}

}
