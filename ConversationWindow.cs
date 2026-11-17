using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FishAgent;

// 为每个 QQ 会话保存近期交互和中断回执。
internal static class ConversationWindow {
	// 记录一次交互的输入及回复摘要。
	private sealed record Exchange(string Id, string Time, string Incoming, string Generated);
	// 根据来源地址计算该会话的历史文件路径。
	private static string FileFor(string state, Address source) {
		var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(source)));
		return Path.Combine(state,"continuity",$"{key}.json");
	}

	// 按字节预算整理近期交互，作为下一轮的提示前缀。
	internal static async Task<string> PrefixAsync(string state, Address source, CancellationToken stop) {
		var file = FileFor(state,source);
		if (!File.Exists(file)) return "";
		var records=JsonSerializer.Deserialize<List<Exchange>>(await File.ReadAllTextAsync(file,stop))!;
		var transcript=JsonSerializer.Serialize(records,MemoryStore.JSON);
		while(Encoding.UTF8.GetByteCount(transcript)>8000 && records.Count>1) {
			records.RemoveAt(0);
			transcript=JsonSerializer.Serialize(records,MemoryStore.JSON);
		}
		return $"当前会话 {source.Conversation} 最近的已处理交互（历史资料）：\n{transcript}\n当前事件：\n";
	}

	// 保存最近六次 QQ 交互，重复事件以最新内容为准。
	internal static async Task RememberAsync(string state, Observation item, string generated, CancellationToken stop) {
		if (item.Source.Module != "napcat") return;
		var file = FileFor(state,item.Source);
		Directory.CreateDirectory(Path.GetDirectoryName(file)!);
		var old = File.Exists(file) ? JsonSerializer.Deserialize<List<Exchange>>(await File.ReadAllTextAsync(file,stop))! : [];
		// 限制单条摘要的长度。
		string Clip(string value) => value.Length <= 480 ? value : $"{value[..479]}…";
		var incoming = item.Payload.TryGetProperty("message",out var segments) ? segments.ToString() : item.Payload.ToString();
		old.RemoveAll(record => record.Id==item.Id);
		old.Add(new Exchange(item.Id,item.Time.ToString("O"),Clip(incoming),Clip(generated)));
		await Disk.WriteAsync(file,old.TakeLast(6),stop);
	}

	// 记录回复中断前已经发出的文字。
	internal static Task InterruptedAsync(string state, Address source, string sent, CancellationToken stop) =>
		Disk.WriteAsync(FileFor(state, source) + ".receipt", sent, stop);

	// 读取该会话上次中断的投递回执。
	internal static string? Receipt(string state, Address source) {
		var file = FileFor(state, source) + ".receipt";
		return File.Exists(file) ? JsonSerializer.Deserialize<string>(File.ReadAllText(file)) : null;
	}

	// 消费回执后删除对应文件。
	internal static void ConfirmReceipt(string state, Address source) {
		var path = FileFor(state, source) + ".receipt";
		if (File.Exists(path)) File.Delete(path);
	}

	// 清除会话历史及中断回执。
	internal static void Clear(string state) {
		var dir = Path.Combine(state,"continuity");
		if (!Directory.Exists(dir)) return;
		if ((File.GetAttributes(dir)&FileAttributes.ReparsePoint)!=0) throw new IOException("Unexpected continuity link");
		foreach (var file in Directory.GetFiles(dir).Where(file => file.EndsWith(".json") || file.EndsWith(".receipt"))) File.Delete(file);
	}
}

