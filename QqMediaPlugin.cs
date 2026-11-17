using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FishAgent;

// 从允许的缓存目录或 QQ 下载地址将附件保存到领地。
internal static partial class QqMediaPlugin {
	private const long Limit = 128L * 1024 * 1024;
	private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(45) };

	// 定位事件中的图片或文件，验证来源后保存到指定位置。
	internal static async Task<object> SaveAsync(JsonElement message, int index, string destination, string domain, string[] roots,
		Func<string,object,CancellationToken,Task<JsonElement>> call, CancellationToken stop) {
		var relative = Path.GetRelativePath(domain, Path.GetFullPath(destination,domain));
		if (relative is "." or ".." || Path.IsPathRooted(relative) || relative.StartsWith($"..{Path.DirectorySeparatorChar}") ||
			relative.Split(Path.DirectorySeparatorChar).Any(part=>part.IndexOfAny(Path.GetInvalidFileNameChars())>=0 || part.EndsWith('.') || part.EndsWith(' ') ||
			Regex.IsMatch(part,@"^(CON(IN\$|OUT\$)?|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(\.|$)",RegexOptions.IgnoreCase))) throw new ArgumentException("请选择 Fish 下的新文件。");
		destination=Path.Combine(domain,relative);
		CheckPath(Path.GetDirectoryName(destination)!);
		if(File.Exists(destination)) throw new IOException("目标已存在。");
		JsonElement data; string type;
		if(message.TryGetProperty("message",out var segments) && segments.ValueKind==JsonValueKind.Array && index>=0 && index<segments.GetArrayLength()) {
			var segment=segments[index]; data=segment.GetProperty("data"); type=segment.GetProperty("type").GetString()!;
		} else if(index==0 && Text(message,"notice_type")=="group_upload") {data=message.GetProperty("file"); type="file";}
		else throw new ArgumentException("找不到指定的消息段。");
		if(type is not ("image" or "file")) throw new ArgumentException("仅支持图片和文件。");
		if(long.TryParse(Text(data,"size")??Text(data,"file_size"),out var size) && size>Limit) throw new IOException("附件超过 128 MiB。");
		var ids=new[]{Text(data,"file_id"),Text(data,"id"),Text(data,"file")}.Where(id=>id!=null && Regex.IsMatch(id,@"\A[A-Za-z0-9_.+/={}\-]{1,4096}\z") && !id.StartsWith("//") && !id.Contains("..")).Distinct();
		string? url=Text(data,"url");
		foreach(var id in ids) {
			JsonElement answer;
			try {answer=await call(type=="image"?"get_image":"get_file",new{file_id=id},stop);}
			catch(IOException) {continue;}
			var source=Text(answer,"file");
			if(source!=null && Path.IsPathFullyQualified(source) && roots.Any(root=>Inside(root,source)) && File.Exists(source)) {
				CheckPath(source);
				await using var input=File.OpenRead(source);
				if(input.Length>Limit) throw new IOException("附件超过 128 MiB。");
				return await CopyAsync(input,destination,stop);
			}
			if(ApprovedUrl(Text(answer,"url"))) url=Text(answer,"url");
		}
		if(!ApprovedUrl(url) && type=="file" && Text(message,"group_id") is {} group && (Text(data,"id")??Text(data,"file_id")) is {} file_id) {
			var answer=await call("get_group_file_url",new{group_id=group,file_id},stop);
			url=Text(answer,"url");
		}
		if(!ApprovedUrl(url)) throw new IOException("未取得缓存文件或支持的 HTTPS QQ 下载链接；请重新发送已过期的附件。");
		using var response=await Client.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,stop);
		if(!response.IsSuccessStatusCode || response.Content.Headers.ContentLength>Limit) throw new IOException($"QQ 下载未成功 (HTTP {(int)response.StatusCode} 或大小超限)。");
		await using var stream=await response.Content.ReadAsStreamAsync(stop);
		return await CopyAsync(stream,destination,stop);
	}

	// 检查下载地址的协议和主机是否受支持。
	internal static bool ApprovedUrl(string? value) => Uri.TryCreate(value,UriKind.Absolute,out var uri) && uri.Scheme=="https" && uri.IsDefaultPort && uri.UserInfo=="" &&
		new[]{"qq.com","qpic.cn","gtimg.cn","gtimg.com"}.Any(s=>uri.IdnHost==s || uri.IdnHost.EndsWith("."+s,StringComparison.OrdinalIgnoreCase));
	// 读取附件元数据中的文本或数值字段。
	private static string? Text(JsonElement obj,string key) => obj.TryGetProperty(key,out var val) && val.ValueKind is JsonValueKind.String or JsonValueKind.Number ? val.ToString():null;
	// 判断缓存文件是否位于指定根目录内。
	private static bool Inside(string root,string source) {
		var r=Path.GetRelativePath(root,source);
		return !Path.IsPathRooted(r) && r!=".." && !r.StartsWith($"..{Path.DirectorySeparatorChar}");
	}
	// 检查路径及其父目录是否包含重解析点。
	private static void CheckPath(string path) {
		for(var current=path;current!=null;current=Path.GetDirectoryName(current))
			if((File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0) throw new IOException("不跟随链接。");
	}
	// 在大小限制内复制数据，写完后移动到目标文件。
	private static async Task<object> CopyAsync(Stream input,string destination,CancellationToken stop) {
		var temp=destination+"."+Guid.NewGuid().ToString("N")+".part";
		long count=0;
		try {
			await using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
				var block=new byte[81920]; int n;
				while((n=await input.ReadAsync(block,stop))!=0) {
					count+=n; if(count>Limit) throw new IOException("附件超过 128 MiB。");
					await output.WriteAsync(block.AsMemory(0,n),stop);
				}
			}
			stop.ThrowIfCancellationRequested();
			File.Move(temp,destination);
			return new{path=destination,bytes=count};
		} finally {File.Delete(temp);}
	}
}
