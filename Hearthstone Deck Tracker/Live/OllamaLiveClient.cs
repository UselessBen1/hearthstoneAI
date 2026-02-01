using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Hearthstone_Deck_Tracker.Utility.Logging;
using Hearthstone_Deck_Tracker.Windows;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Hearthstone_Deck_Tracker.Live
{
	internal static class OllamaLiveClient
	{
		private sealed class QueueItem
		{
			public QueueItem(string json)
			{
				Json = json;
			}

			public string Json { get; }
		}

		private static readonly object QueueLock = new();
		private static readonly Queue<QueueItem> Queue = new();
		private static bool _workerRunning;
		private static DateTime _lastSentUtc = DateTime.MinValue;

		public static void Reset()
		{
			lock(QueueLock)
			{
				Queue.Clear();
				_lastSentUtc = DateTime.MinValue;
			}
		}

		public static void EnqueueBoardState(Dictionary<string, object?> payload)
		{
			if(!Config.Instance.OllamaLiveEnabled || !Config.Instance.OllamaSendBoardState)
				return;
			EnqueueInternal(payload);
		}

		public static void EnqueueEvent(Dictionary<string, object?> payload)
		{
			if(!Config.Instance.OllamaLiveEnabled || !Config.Instance.OllamaSendEvents)
				return;
			EnqueueInternal(payload);
		}

		private static void EnqueueInternal(object payload)
		{
			try
			{
				var json = JsonConvert.SerializeObject(
					payload,
					Formatting.None,
					new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }
				);

				lock(QueueLock)
				{
					var maxQueue = Math.Max(1, Config.Instance.OllamaMaxQueue);
					while(Queue.Count >= maxQueue)
						Queue.Dequeue();
					Queue.Enqueue(new QueueItem(json));
					if(!_workerRunning)
					{
						_workerRunning = true;
						Task.Run(ProcessQueueAsync);
					}
				}
			}
			catch(Exception ex)
			{
				Log.Warn($"Ollama enqueue failed: {ex}");
			}
		}

		private static async Task ProcessQueueAsync()
		{
			while(true)
			{
				QueueItem item;
				lock(QueueLock)
				{
					if(Queue.Count == 0)
					{
						_workerRunning = false;
						return;
					}
					item = Queue.Dequeue();
				}

				await SendAsync(item);
			}
		}

		private static async Task SendAsync(QueueItem item)
		{
			if(!Config.Instance.OllamaLiveEnabled)
				return;

			var minInterval = Math.Max(0, Config.Instance.OllamaMinIntervalMs);
			if(minInterval > 0)
			{
				var elapsed = (DateTime.UtcNow - _lastSentUtc).TotalMilliseconds;
				if(elapsed < minInterval)
					await Task.Delay(minInterval - (int)elapsed);
			}

			try
			{
				using var request = BuildRequest(item.Json);
				if(request == null)
					return;
				using var response = await Core.HttpClient.SendAsync(request);
				_lastSentUtc = DateTime.UtcNow;
				var responseText = Config.Instance.OllamaShowResponseWindow
					? await response.Content.ReadAsStringAsync()
					: string.Empty;
				if(!response.IsSuccessStatusCode)
				{
					Log.Warn($"Ollama request failed ({(int)response.StatusCode} {response.ReasonPhrase}).");
				}
				if(!string.IsNullOrWhiteSpace(responseText))
					ShowResponse(responseText);
			}
			catch(Exception ex)
			{
				_lastSentUtc = DateTime.UtcNow;
				Log.Warn($"Ollama request failed: {ex}");
			}
		}

		private static HttpRequestMessage? BuildRequest(string payloadJson)
		{
			var endpoint = Config.Instance.OllamaEndpoint;
			if(string.IsNullOrWhiteSpace(endpoint))
				return null;
			if(!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
			{
				Log.Warn($"Invalid Ollama endpoint: {endpoint}");
				return null;
			}

			var model = Config.Instance.OllamaModel;
			if(string.IsNullOrWhiteSpace(model))
				return null;

			var systemPrompt = Config.Instance.OllamaSystemPrompt;
			var useChat = uri.AbsolutePath.EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase);
			Dictionary<string, object?> requestBody;
			if(useChat)
			{
				var messages = new List<Dictionary<string, string>>();
				if(!string.IsNullOrWhiteSpace(systemPrompt))
					messages.Add(new Dictionary<string, string>
					{
						["role"] = "system",
						["content"] = systemPrompt
					});
				messages.Add(new Dictionary<string, string>
				{
					["role"] = "user",
					["content"] = payloadJson
				});
				requestBody = new Dictionary<string, object?>
				{
					["model"] = model,
					["messages"] = messages,
					["stream"] = false
				};
			}
			else
			{
				requestBody = new Dictionary<string, object?>
				{
					["model"] = model,
					["prompt"] = payloadJson,
					["stream"] = false
				};
				if(!string.IsNullOrWhiteSpace(systemPrompt))
					requestBody["system"] = systemPrompt;
			}

			var json = JsonConvert.SerializeObject(requestBody, Formatting.None);
			return new HttpRequestMessage(HttpMethod.Post, uri)
			{
				Content = new StringContent(json, Encoding.UTF8, "application/json")
			};
		}

		private static void ShowResponse(string responseJson)
		{
			if(!Config.Instance.OllamaShowResponseWindow)
				return;
			var parsed = TryParseResponse(responseJson);
			OllamaResponseWindow.ShowOrUpdate(parsed.Response, parsed.Meta);
		}

		private static (string Response, string Meta) TryParseResponse(string responseJson)
		{
			if(string.IsNullOrWhiteSpace(responseJson))
				return (string.Empty, string.Empty);
			try
			{
				var json = JObject.Parse(responseJson);
				var response = json.Value<string>("response")
					?? json["message"]?["content"]?.ToString()
					?? json.Value<string>("error")
					?? responseJson;

				var metaParts = new List<string>();
				var model = json.Value<string>("model");
				if(!string.IsNullOrWhiteSpace(model))
					metaParts.Add($"model: {model}");
				var createdAt = json.Value<string>("created_at");
				if(!string.IsNullOrWhiteSpace(createdAt))
					metaParts.Add($"created_at: {createdAt}");
				var doneReason = json.Value<string>("done_reason");
				if(!string.IsNullOrWhiteSpace(doneReason))
					metaParts.Add($"done_reason: {doneReason}");

				return (response ?? string.Empty, string.Join(" | ", metaParts));
			}
			catch(Exception)
			{
				return (responseJson, string.Empty);
			}
		}
	}
}
