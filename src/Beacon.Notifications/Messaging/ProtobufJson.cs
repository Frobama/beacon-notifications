using Google.Protobuf;

namespace Beacon.Notifications.Messaging;

public static class ProtobufJson
{
    public static string Format<TMessage>(TMessage message)
        where TMessage : IMessage<TMessage> =>
        JsonFormatter.Default.Format(message);

    public static TMessage Parse<TMessage>(string json, MessageParser<TMessage> parser)
        where TMessage : IMessage<TMessage> =>
        parser.ParseJson(json);
}
