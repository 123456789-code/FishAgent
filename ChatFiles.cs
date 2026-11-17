using System.Security.Cryptography;

namespace FishAgent;

// 给模型提供相对领地路径；用户提供的文件名只作为显示信息和扩展名来源。
internal static class ChatFiles {
	internal static async Task<string> SaveAsync(string root, LocalImages.Upload file, CancellationToken stop) {
		var extension=Path.GetExtension(file.Name).ToLowerInvariant();
		if(extension.Length>12 || extension.Skip(1).Any(c=>!char.IsAsciiLetterOrDigit(c))) extension="";
		string key=Convert.ToHexString(SHA256.HashData(file.Bytes));
		var name="upload-"+key+extension;
		var destination=Path.Combine(root,name);
		if((File.GetAttributes(root)&FileAttributes.ReparsePoint)!=0) throw new IOException("领地路径已重定向");
		var temp=Path.Combine(root,"upload-"+Guid.NewGuid().ToString("N")+".part");
		try {
			await using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
				await output.WriteAsync(file.Bytes,stop);
			try {File.Move(temp,destination);}
			catch(IOException) when(File.Exists(destination)) {
				if((File.GetAttributes(destination)&FileAttributes.ReparsePoint)!=0) throw;
				using var existing=File.OpenRead(destination);
				if(Convert.ToHexString(await SHA256.HashDataAsync(existing,stop))!=key) throw;
			}
			return name;
		} finally {File.Delete(temp);}
	}
}
