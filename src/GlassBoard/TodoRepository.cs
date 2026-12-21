using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace GlassBoard;

[DataContract]
public sealed class TodoItem
{
	[DataMember(Name = "id", Order = 1)]
	public string Id = Guid.NewGuid().ToString("N");
	[DataMember(Name = "text", Order = 2)]
	public string Text = "";
	[DataMember(Name = "created", Order = 3)]
	public long Created = DateTime.UtcNow.Ticks;
	[DataMember(Name = "done", Order = 4)]
	public long Done = 0;
}

// 随手记组件内置待办：todos.json 独立存储，与 notes.json 互不干扰。
// 语义：Done==0 = 今日待办（进行中）；Done>0 = 历史待办（已完成，可一键清空）。
public sealed class TodoRepository : IDisposable
{
	private readonly string path;

	public List<TodoItem> Items = new List<TodoItem>();

	public TodoRepository()
	{
		path = Path.Combine(Store.Folder, "todos.json");
		Load();
	}

	private void Load()
	{
		try
		{
			if (File.Exists(path))
			{
				using FileStream stream = File.OpenRead(path);
				Items = (List<TodoItem>)new DataContractJsonSerializer(typeof(List<TodoItem>)).ReadObject(stream) ?? new List<TodoItem>();
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			Items = new List<TodoItem>();
		}
	}

	public void Save()
	{
		try
		{
			byte[] bytes;
			using (MemoryStream stream = new MemoryStream())
			{
				new DataContractJsonSerializer(typeof(List<TodoItem>)).WriteObject(stream, Items);
				bytes = stream.ToArray();
			}
			File.WriteAllBytes(path, bytes);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	public void Add(string text)
	{
		Items.Add(new TodoItem
		{
			Text = text
		});
		Save();
	}

	public void SetDone(string id, bool done)
	{
		TodoItem todoItem = Items.FirstOrDefault((TodoItem t) => t.Id == id);
		if (todoItem != null)
		{
			todoItem.Done = (done ? DateTime.UtcNow.Ticks : 0);
			Save();
		}
	}

	public void Remove(string id)
	{
		Items.RemoveAll((TodoItem t) => t.Id == id);
		Save();
	}

	public void ClearHistory()
	{
		Items.RemoveAll((TodoItem t) => t.Done > 0);
		Save();
	}

	public List<TodoItem> Today()
	{
		return Items.Where((TodoItem t) => t.Done == 0).OrderBy((TodoItem t) => t.Created).ToList();
	}

	public List<TodoItem> History()
	{
		return Items.Where((TodoItem t) => t.Done > 0).OrderByDescending((TodoItem t) => t.Done).ToList();
	}

	public void Dispose()
	{
		Save();
	}
}
