using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

sealed class TelegramGateway(IConfiguration config) : IDisposable
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(45) };
    public bool Configured => !string.IsNullOrWhiteSpace(config["Telegram:Token"]);
    private string Url(string method, bool file = false) =>
        $"https://api.telegram.org/{(file ? "file/" : "")}bot{config["Telegram:Token"]}/{method}";

    public async Task<JsonElement> Call(string method, object body, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(Url(method), body, ct);
        if (!response.IsSuccessStatusCode) throw new TelegramFailure(response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        if (!json.TryGetProperty("result", out var result)) throw new TelegramFailure(HttpStatusCode.BadGateway);
        return result;
    }

    public Task<JsonElement> Send(long chat, string text, CancellationToken ct) =>
        Call("sendMessage", new { chat_id = chat, text }, ct);

    public Task<JsonElement> SendWithButtons(long chat, string text, IReadOnlyList<TelegramButton> buttons, CancellationToken ct) =>
        Call("sendMessage", new
        {
            chat_id = chat,
            text,
            reply_markup = new { inline_keyboard = buttons.Select(button => new[] { button }) }
        }, ct);

    public async Task<byte[]> Download(string fileId, CancellationToken ct)
    {
        var file = await Call("getFile", new { file_id = fileId }, ct);
        var path = file.GetProperty("file_path").GetString()!;
        using var response = await http.GetAsync(Url(path, true), HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new TelegramFailure(response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var limit = config.GetValue("Photos:MaxBytes", 2_000_000);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (output.Length + read > limit) throw new Rule("Фото превышает допустимый размер.", 400);
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    public async Task SendPhoto(long chat, byte[] bytes, string mediaType, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(chat.ToString()), "chat_id");
        var image = new ByteArrayContent(bytes);
        image.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        form.Add(image, "photo", mediaType == "image/png" ? "card.png" : "card.jpg");
        using var response = await http.PostAsync(Url("sendPhoto"), form, ct);
        if (!response.IsSuccessStatusCode) throw new TelegramFailure(response.StatusCode);
    }

    public void Dispose() => http.Dispose();
}

sealed record TelegramButton(string text, string callback_data);

sealed class TelegramFailure(HttpStatusCode status) : Exception
{
    public HttpStatusCode Status { get; } = status;
}
