using System.Diagnostics;
using System.Text.Json;

namespace FishAgent;

// 从配置的 QQ 图片缓存中提取模型可读取的图像。
public sealed class NapCatImages(string node, string[] roots, string owner, string bot) {
	// 调用缓存读取器，将图片消息段转换为模型输入。
	public async Task<IEnumerable<object>> ReadAsync(Observation observation, CancellationToken stop) {
		if (observation.Source.Module != "napcat" || !observation.Payload.TryGetProperty("message", out var message) ||
			message.ValueKind != JsonValueKind.Array) return [];
		var images = message.EnumerateArray().Where(segment => segment.TryGetProperty("type", out var type) && type.GetString() == "image")
			.Take(8).Select(segment => segment.GetProperty("data").Clone()).ToArray();
		if (images.Length == 0) return [];
		var start = new ProcessStartInfo(node) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true };
		start.Environment.Remove("FISH_NAPCAT_TOKEN");
		start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Media", "read-images.cjs"));
		using var process = Process.Start(start) ?? throw new IOException("Image reader unavailable.");
		try {
			var reading = process.StandardOutput.ReadToEndAsync(stop);
			await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { images, roots, owner, bot }).AsMemory(), stop);
			process.StandardInput.Close();
			await process.WaitForExitAsync(stop);
			var raw = await reading;
			if (process.ExitCode != 0) return [new { type = "text", text = "本轮 QQ 图片读取失败。" }];
			return JsonSerializer.Deserialize<JsonElement[]>(raw)!.Cast<object>().ToArray();
		} finally {
			if (!process.HasExited) process.Kill(true);
		}
	}
}
