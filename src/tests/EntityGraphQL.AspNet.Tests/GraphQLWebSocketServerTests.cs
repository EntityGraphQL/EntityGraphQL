using System.ComponentModel.DataAnnotations;
using System.Net.WebSockets;
using EntityGraphQL.AspNet.WebSockets;
using EntityGraphQL.Schema;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace EntityGraphQL.AspNet.Tests;

/// <summary>
/// Main focus is testing the websocket server responds to the client events correctly, does the correct errors etc
///
/// Remember:
///     ReceiveAsync is data the GraphQLWebSocketServer is receiving from the client.
///     SendAsync is data the GraphQLWebSocketServer is sending to the client.
/// </summary>
public class GraphQLWebSocketServerTests
{
    private static (GraphQLWebSocketServer<TestQueryContext>, MockSocket, Mock<HttpContext>) Setup()
    {
        var httpContext = SetupMockHttpContext();
        var socket = new MockSocket();
        var server = new GraphQLWebSocketServer<TestQueryContext>(socket.Object, httpContext.Object);
        return (server, socket, httpContext);
    }

    [Fact]
    public async Task TestMessageTooLargeClosesConnection()
    {
        var httpContext = SetupMockHttpContext();
        var socket = new MockSocket();
        var server = new GraphQLWebSocketServer<TestQueryContext>(socket.Object, httpContext.Object, null, new GraphQLWebSocketOptions { MaxMessageSizeBytes = 10 });

        socket.SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\", \"padding\":\"{new string('x', 100)}\"}}");
        socket.SetupAndAssertCloseAsync((int)WebSocketCloseStatus.MessageTooBig, "Message too large");

        await server.HandleAsync();

        socket.Verify(s => s.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message too large", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TestMalformedJsonClosesConnectionNotCrash()
    {
        var (server, socket, _) = Setup();

        socket.SetupReceiveAsync("{ this is not valid json !!");
        socket.SetupAndAssertCloseAsync(4400, "Invalid message - could not parse JSON");

        await server.HandleAsync();

        socket.Verify(s => s.CloseAsync((WebSocketCloseStatus)4400, "Invalid message - could not parse JSON", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TestConnectionInitTimeoutClosesConnection()
    {
        var httpContext = SetupMockHttpContext();
        var socket = new MockSocket();
        var server = new GraphQLWebSocketServer<TestQueryContext>(
            socket.Object,
            httpContext.Object,
            null,
            new GraphQLWebSocketOptions { ConnectionInitTimeout = TimeSpan.FromMilliseconds(100) }
        );

        // the client connects but never sends connection_init - receive blocks until the server closes
        socket
            .Setup(s => s.ReceiveAsync(It.IsAny<ArraySegment<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(
                async (ArraySegment<byte> segment, CancellationToken token) =>
                {
                    await Task.Delay(Timeout.Infinite, token);
                    return new WebSocketReceiveResult(0, WebSocketMessageType.Text, true);
                }
            );
        socket.SetupAndAssertCloseAsync(4408, "Connection initialisation timeout");

        await server.HandleAsync();

        socket.Verify(s => s.CloseAsync((WebSocketCloseStatus)4408, "Connection initialisation timeout", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TestConnectionInitGetAcknowledgement()
    {
        var (server, socket, _) = Setup();

        var sequence = new MockSequence();
        socket.InSequence(sequence).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        // next read close the socked to end things
        socket.InSequence(sequence).SetupReceiveCloseAsync();

        socket.SetupAndAssertSendAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionAck}\"}}");

        socket.SetupAndAssertCloseAsync((int)WebSocketCloseStatus.NormalClosure, "Test over");

        await server.HandleAsync();
    }

    [Fact]
    public async Task TestTooManyConnectionInitError()
    {
        var (server, socket, _) = Setup();

        var sequence = new MockSequence();
        socket.InSequence(sequence).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        // client sends again
        socket.InSequence(sequence).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");

        socket.SetupAndAssertSendAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionAck}\"}}");

        socket.SetupAndAssertCloseAsync(4429, "Too many initialisation requests");

        await server.HandleAsync();
    }

    [Fact]
    public async Task TestPingSendsPong()
    {
        var (server, socket, _) = Setup();

        var sequence = new MockSequence();
        socket.InSequence(sequence).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.Ping}\"}}");
        // next read close the socked to end things
        socket.InSequence(sequence).SetupReceiveCloseAsync();

        socket.SetupAndAssertSendAsync($"{{\"type\":\"{GraphQLWSMessageType.Pong}\"}}");

        socket.SetupAndAssertCloseAsync((int)WebSocketCloseStatus.NormalClosure, "Test over");

        await server.HandleAsync();
    }

    [Fact]
    public async Task TestSubscribeNoAck()
    {
        var (server, socket, _) = Setup();

        socket.SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.Subscribe}\"}}");

        socket.SetupAndAssertCloseAsync(4401, "Unauthorized");

        await server.HandleAsync();
    }

    [Fact]
    public async Task TestSubscribeInvalidNoId()
    {
        var (server, socket, _) = Setup();

        var sequence = new MockSequence();
        socket.InSequence(sequence).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        socket.InSequence(sequence).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.Subscribe}\"}}");

        socket.SetupAndAssertSendAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionAck}\"}}");

        socket.SetupAndAssertCloseAsync(4400, "Invalid subscribe message, missing id field.");

        await server.HandleAsync();
    }

    [Fact]
    public async Task TestSubscribeInvalidNoPayload()
    {
        var (server, socket, _) = Setup();

        var sequence = new MockSequence();
        socket.InSequence(sequence).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        socket.InSequence(sequence).SetupReceiveAsync($"{{\"id\":\"{Guid.NewGuid()}\",\"type\":\"{GraphQLWSMessageType.Subscribe}\"}}");

        socket.SetupAndAssertSendAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionAck}\"}}");

        socket.SetupAndAssertCloseAsync(4400, "Invalid subscribe message, missing payload field.");

        await server.HandleAsync();
    }

    [Fact]
    public async Task TestSubscribeSuccess()
    {
        var (server, socket, _) = Setup();

        var sequence = new MockSequence();
        socket.InSequence(sequence).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        socket
            .InSequence(sequence)
            .SetupReceiveAsync(
                new GraphQLWSRequest
                {
                    Id = Guid.NewGuid().ToString(),
                    Type = GraphQLWSMessageType.Subscribe,
                    Payload = new QueryRequest { Query = "subscription DoIt { onMessage { text } }" },
                }
            );
        socket.InSequence(sequence).SetupReceiveCloseAsync();

        socket.SetupAndAssertSendAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionAck}\"}}");

        socket.SetupAndAssertCloseAsync((int)WebSocketCloseStatus.NormalClosure, "Test over");

        await server.HandleAsync();
    }

    [Fact]
    public async Task TestSubscribeSameId()
    {
        var (server, socket, _) = Setup();
        var id = Guid.NewGuid().ToString();

        var sequence = new MockSequence();
        socket.InSequence(sequence).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        socket
            .InSequence(sequence)
            .SetupReceiveAsync(
                new GraphQLWSRequest
                {
                    Id = id,
                    Type = GraphQLWSMessageType.Subscribe,
                    Payload = new QueryRequest { Query = "subscription DoIt { onMessage { text } }" },
                }
            );
        socket
            .InSequence(sequence)
            .SetupReceiveAsync(
                new GraphQLWSRequest
                {
                    Id = id,
                    Type = GraphQLWSMessageType.Subscribe,
                    Payload = new QueryRequest { Query = "subscription DoIt { onMessage { text } }" },
                }
            );

        socket.SetupAndAssertSendAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionAck}\"}}");

        socket.SetupAndAssertCloseAsync(4409, $"Subscriber for {id} already exists");

        await server.HandleAsync();
    }

    [Fact]
    public async Task TestNextIsSent()
    {
        var (server, socket, httpContext) = Setup();
        var id = Guid.NewGuid().ToString();
        var chatService = httpContext.Object.RequestServices.GetService<TestChatService>()!;

        var recvSeq = new MockSequence();
        socket.InSequence(recvSeq).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        socket
            .InSequence(recvSeq)
            .SetupReceiveAsync(
                new GraphQLWSRequest
                {
                    Id = id,
                    Type = GraphQLWSMessageType.Subscribe,
                    Payload = new QueryRequest { Query = "subscription DoIt { onMessage { text } }" },
                },
                async () =>
                {
                    // this runs after server has received the message
                    // We don't know whenthe execution of the subscribe finishes though so we wait a bit :(
                    await Task.Delay(100);
                    chatService.PostMessage("Hello");
                }
            );
        socket.InSequence(recvSeq).SetupReceiveCloseAsync();

        var sendSeq = new MockSequence();
        socket.InSequence(sendSeq).SetupAndAssertSendAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionAck}\"}}");
        socket.InSequence(sendSeq).SetupAndAssertSendAsync($"{{\"payload\":{{\"data\":{{\"onMessage\":{{\"text\":\"Hello\"}}}}}},\"id\":\"{id}\",\"type\":\"{GraphQLWSMessageType.Next}\"}}");

        socket.SetupAndAssertCloseAsync((int)WebSocketCloseStatus.NormalClosure, "Test over");

        await server.HandleAsync();
    }

    [Fact]
    public async Task TestMultipleEventsAreDeliveredInOrder()
    {
        // events are executed by a background consumer per subscription (so the publisher never blocks) -
        // delivery must still be in publish order. This test holds the connection open until the events
        // actually arrive, so it can not pass vacuously
        var (server, socket, httpContext) = Setup();
        var id = Guid.NewGuid().ToString();
        var chatService = httpContext.Object.RequestServices.GetService<TestChatService>()!;

        var sentMessages = new List<string>();
        var allNextsReceived = new TaskCompletionSource();
        socket
            .Setup(s => s.SendAsync(It.IsAny<ArraySegment<byte>>(), It.IsAny<System.Net.WebSockets.WebSocketMessageType>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(
                (ArraySegment<byte> segment, System.Net.WebSockets.WebSocketMessageType _, bool _, CancellationToken _) =>
                {
                    lock (sentMessages)
                    {
                        sentMessages.Add(System.Text.Encoding.UTF8.GetString(segment));
                        if (sentMessages.Count(m => m.Contains($"\"type\":\"{GraphQLWSMessageType.Next}\"")) == 3)
                            allNextsReceived.TrySetResult();
                    }
                }
            );

        var recvSeq = new MockSequence();
        socket.InSequence(recvSeq).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        socket
            .InSequence(recvSeq)
            .SetupReceiveAsync(
                new GraphQLWSRequest
                {
                    Id = id,
                    Type = GraphQLWSMessageType.Subscribe,
                    Payload = new QueryRequest { Query = "subscription DoIt { onMessage { text } }" },
                },
                () =>
                {
                    // wait until the subscribe execution has registered its observer before publishing
                    var broadcaster = (EntityGraphQL.Subscriptions.Broadcaster<Message>)chatService.Subscribe();
                    var waited = 0;
                    while (broadcaster.Subscribers.Count == 0 && waited < 5000)
                    {
                        Thread.Sleep(10);
                        waited += 10;
                    }
                    chatService.PostMessage("one");
                    chatService.PostMessage("two");
                    chatService.PostMessage("three");
                }
            );
        // hold the connection open until all events have been delivered, then close
        socket
            .InSequence(recvSeq)
            .Setup(s => s.ReceiveAsync(It.IsAny<ArraySegment<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(
                async (ArraySegment<byte> _, CancellationToken ct) =>
                {
                    await allNextsReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    return new System.Net.WebSockets.WebSocketReceiveResult(0, System.Net.WebSockets.WebSocketMessageType.Close, true, System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "Test over");
                }
            );

        socket.SetupAndAssertCloseAsync((int)System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "Test over");

        await server.HandleAsync();

        var nextMessages = sentMessages.Where(m => m.Contains($"\"type\":\"{GraphQLWSMessageType.Next}\"")).ToList();
        Assert.Equal(3, nextMessages.Count);
        Assert.Contains("\"text\":\"one\"", nextMessages[0]);
        Assert.Contains("\"text\":\"two\"", nextMessages[1]);
        Assert.Contains("\"text\":\"three\"", nextMessages[2]);
    }

    [Fact]
    public async Task TestQueryOverWebsocket()
    {
        var (server, socket, httpContext) = Setup();
        httpContext.Object.RequestServices.GetRequiredService<TestQueryContext>().Messages.Add(new Message { Text = "Hello" });
        var id = Guid.NewGuid().ToString();

        var recvSeq = new MockSequence();
        socket.InSequence(recvSeq).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        socket
            .InSequence(recvSeq)
            .SetupReceiveAsync(
                new GraphQLWSRequest
                {
                    Id = id,
                    Type = GraphQLWSMessageType.Subscribe,
                    Payload = new QueryRequest { Query = "query GetIt { messages { text } }" },
                }
            );
        socket.InSequence(recvSeq).SetupReceiveCloseAsync();

        var sendSeq = new MockSequence();
        socket.InSequence(sendSeq).SetupAndAssertSendAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionAck}\"}}");
        socket.InSequence(sendSeq).SetupAndAssertSendAsync($"{{\"payload\":{{\"data\":{{\"messages\":[{{\"text\":\"Hello\"}}]}}}},\"id\":\"{id}\",\"type\":\"{GraphQLWSMessageType.Next}\"}}");
        socket.InSequence(sendSeq).SetupAndAssertSendAsync($"{{\"id\":\"{id}\",\"type\":\"{GraphQLWSMessageType.Complete}\"}}");

        socket.SetupAndAssertCloseAsync((int)WebSocketCloseStatus.NormalClosure, "Test over");

        await server.HandleAsync();
    }

    [Fact]
    public async Task TestMutationOverWebsocket()
    {
        var (server, socket, httpContext) = Setup();
        httpContext
            .Object.RequestServices.GetRequiredService<SchemaProvider<TestQueryContext>>()
            .Mutation()
            .Add(
                "postMessage",
                (string text, TestChatService chat) =>
                {
                    chat.PostMessage(text);
                    return new Message { Text = text };
                }
            );
        var id = Guid.NewGuid().ToString();

        var recvSeq = new MockSequence();
        socket.InSequence(recvSeq).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        socket
            .InSequence(recvSeq)
            .SetupReceiveAsync(
                new GraphQLWSRequest
                {
                    Id = id,
                    Type = GraphQLWSMessageType.Subscribe,
                    Payload = new QueryRequest { Query = "mutation MutateIt { postMessage(text: \"hey\") { text } }" },
                }
            );

        socket.InSequence(recvSeq).SetupReceiveCloseAsync();

        var sendSeq = new MockSequence();
        socket.InSequence(sendSeq).SetupAndAssertSendAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionAck}\"}}");
        socket.InSequence(sendSeq).SetupAndAssertSendAsync($"{{\"payload\":{{\"data\":{{\"postMessage\":{{\"text\":\"hey\"}}}}}},\"id\":\"{id}\",\"type\":\"{GraphQLWSMessageType.Next}\"}}");
        socket.InSequence(sendSeq).SetupAndAssertSendAsync($"{{\"id\":\"{id}\",\"type\":\"{GraphQLWSMessageType.Complete}\"}}");

        socket.SetupAndAssertCloseAsync((int)WebSocketCloseStatus.NormalClosure, "Test over");

        await server.HandleAsync();
    }

    private static List<string> CaptureSentMessages(MockSocket socket)
    {
        var sent = new List<string>();
        socket
            .Setup(s => s.SendAsync(It.IsAny<ArraySegment<byte>>(), It.IsAny<WebSocketMessageType>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(
                (ArraySegment<byte> segment, WebSocketMessageType _, bool _, CancellationToken _) =>
                {
                    lock (sent)
                        sent.Add(System.Text.Encoding.UTF8.GetString(segment));
                }
            );
        return sent;
    }

    [Fact]
    public async Task TestClientCompleteRemovesSubscriptionSoIdCanBeReused()
    {
        // a client "complete" unsubscribes and disposes the subscription - if it did not, the id would stay
        // registered (leaking the subscription) and re-using it would be rejected as a duplicate
        var (server, socket, _) = Setup();
        var id = Guid.NewGuid().ToString();
        CaptureSentMessages(socket);

        var recvSeq = new MockSequence();
        socket.InSequence(recvSeq).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        socket
            .InSequence(recvSeq)
            .SetupReceiveAsync(
                new GraphQLWSRequest
                {
                    Id = id,
                    Type = GraphQLWSMessageType.Subscribe,
                    Payload = new QueryRequest { Query = "subscription DoIt { onMessage { text } }" },
                }
            );
        socket.InSequence(recvSeq).SetupReceiveAsync($"{{\"id\":\"{id}\",\"type\":\"{GraphQLWSMessageType.Complete}\"}}");
        // the same id again - only valid because the complete above removed the first subscription
        socket
            .InSequence(recvSeq)
            .SetupReceiveAsync(
                new GraphQLWSRequest
                {
                    Id = id,
                    Type = GraphQLWSMessageType.Subscribe,
                    Payload = new QueryRequest { Query = "subscription DoIt { onMessage { text } }" },
                }
            );
        socket.InSequence(recvSeq).SetupReceiveCloseAsync();

        socket.SetupAndAssertCloseAsync((int)WebSocketCloseStatus.NormalClosure, "Test over");

        await server.HandleAsync();

        socket.Verify(s => s.CloseAsync((WebSocketCloseStatus)4409, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        socket.Verify(s => s.CloseAsync(WebSocketCloseStatus.NormalClosure, "Test over", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TestClientCompleteWithNoIdClosesConnection()
    {
        var (server, socket, _) = Setup();

        var recvSeq = new MockSequence();
        socket.InSequence(recvSeq).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        socket.InSequence(recvSeq).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.Complete}\"}}");

        socket.SetupAndAssertSendAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionAck}\"}}");
        socket.SetupAndAssertCloseAsync(4400, "Invalid complete message, missing id field.");

        await server.HandleAsync();

        socket.Verify(s => s.CloseAsync((WebSocketCloseStatus)4400, "Invalid complete message, missing id field.", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TestSubscribeWithInvalidQuerySendsErrorMessage()
    {
        // a subscribe whose operation fails must send an "error" message to the client for that id rather
        // than closing the connection or silently doing nothing
        var (server, socket, _) = Setup();
        var id = Guid.NewGuid().ToString();
        var sent = CaptureSentMessages(socket);

        var recvSeq = new MockSequence();
        socket.InSequence(recvSeq).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        socket
            .InSequence(recvSeq)
            .SetupReceiveAsync(
                new GraphQLWSRequest
                {
                    Id = id,
                    Type = GraphQLWSMessageType.Subscribe,
                    Payload = new QueryRequest { Query = "subscription DoIt { notAFieldOnSubscription { text } }" },
                }
            );
        socket.InSequence(recvSeq).SetupReceiveCloseAsync();

        socket.SetupAndAssertCloseAsync((int)WebSocketCloseStatus.NormalClosure, "Test over");

        await server.HandleAsync();

        var error = Assert.Single(sent, m => m.Contains($"\"type\":\"{GraphQLWSMessageType.Error}\""));
        Assert.Contains(id, error);
        Assert.Contains("notAFieldOnSubscription", error);
    }

    [Fact]
    public async Task TestObservableOnErrorSendsErrorAndEndsSubscription()
    {
        // when the underlying observable faults, the client gets an error message for that operation id and
        // the subscription is removed (per the Rx contract the sequence has terminated)
        var (server, socket, httpContext) = Setup();
        var id = Guid.NewGuid().ToString();
        var chatService = httpContext.Object.RequestServices.GetService<TestChatService>()!;

        var sent = new List<string>();
        var errorReceived = new TaskCompletionSource();
        socket
            .Setup(s => s.SendAsync(It.IsAny<ArraySegment<byte>>(), It.IsAny<WebSocketMessageType>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(
                (ArraySegment<byte> segment, WebSocketMessageType _, bool _, CancellationToken _) =>
                {
                    lock (sent)
                    {
                        sent.Add(System.Text.Encoding.UTF8.GetString(segment));
                        if (sent.Any(m => m.Contains($"\"type\":\"{GraphQLWSMessageType.Error}\"")))
                            errorReceived.TrySetResult();
                    }
                }
            );

        var recvSeq = new MockSequence();
        socket.InSequence(recvSeq).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        socket
            .InSequence(recvSeq)
            .SetupReceiveAsync(
                new GraphQLWSRequest
                {
                    Id = id,
                    Type = GraphQLWSMessageType.Subscribe,
                    Payload = new QueryRequest { Query = "subscription DoIt { onMessage { text } }" },
                },
                () =>
                {
                    var broadcaster = (EntityGraphQL.Subscriptions.Broadcaster<Message>)chatService.Subscribe();
                    var waited = 0;
                    while (broadcaster.Subscribers.Count == 0 && waited < 5000)
                    {
                        Thread.Sleep(10);
                        waited += 10;
                    }
                    broadcaster.OnError(new InvalidOperationException("the stream broke"));
                }
            );
        // hold the connection open until the error has been delivered
        socket
            .InSequence(recvSeq)
            .Setup(s => s.ReceiveAsync(It.IsAny<ArraySegment<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(
                async (ArraySegment<byte> _, CancellationToken ct) =>
                {
                    await errorReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, "Test over");
                }
            );

        socket.SetupAndAssertCloseAsync((int)WebSocketCloseStatus.NormalClosure, "Test over");

        await server.HandleAsync();

        var error = Assert.Single(sent, m => m.Contains($"\"type\":\"{GraphQLWSMessageType.Error}\""));
        Assert.Contains(id, error);
        Assert.Contains("the stream broke", error);
    }

    [Fact]
    public async Task TestEventErrorHasExtensionsOfArgumentValidation()
    {
        // the arguments of a field selected on the event are validated when there is an event
        var (server, socket, httpContext) = Setup();
        httpContext
            .Object.RequestServices.GetRequiredService<SchemaProvider<TestQueryContext>>()
            .Type<Message>()
            .AddField("start", new StartArgs(), (message, args) => message.Text!.Substring(0, args.Length), "Start of the text");
        var id = Guid.NewGuid().ToString();
        var chatService = httpContext.Object.RequestServices.GetRequiredService<TestChatService>();

        var errorSent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        socket
            .Setup(s => s.SendAsync(It.IsAny<ArraySegment<byte>>(), It.IsAny<WebSocketMessageType>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(
                (ArraySegment<byte> segment, WebSocketMessageType _, bool _, CancellationToken _) =>
                {
                    var sent = System.Text.Encoding.UTF8.GetString(segment);
                    if (sent.Contains($"\"type\":\"{GraphQLWSMessageType.Error}\""))
                        errorSent.TrySetResult(sent);
                }
            );

        var recvSeq = new MockSequence();
        socket.InSequence(recvSeq).SetupReceiveAsync($"{{\"type\":\"{GraphQLWSMessageType.ConnectionInit}\"}}");
        socket
            .InSequence(recvSeq)
            .SetupReceiveAsync(
                new GraphQLWSRequest
                {
                    Id = id,
                    Type = GraphQLWSMessageType.Subscribe,
                    Payload = new QueryRequest { Query = "subscription { onMessage { start(length: 20) } }" },
                },
                () =>
                {
                    var broadcaster = (EntityGraphQL.Subscriptions.Broadcaster<Message>)chatService.Subscribe();
                    SpinWait.SpinUntil(() => broadcaster.Subscribers.Count > 0, 5000);
                    chatService.PostMessage("Hello");
                }
            );
        socket
            .InSequence(recvSeq)
            .Setup(s => s.ReceiveAsync(It.IsAny<ArraySegment<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(
                async (ArraySegment<byte> _, CancellationToken ct) =>
                {
                    await errorSent.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, "Test over");
                }
            );
        socket.SetupAndAssertCloseAsync((int)WebSocketCloseStatus.NormalClosure, "Test over");

        await server.HandleAsync();

        var payload = System.Text.Json.JsonDocument.Parse(await errorSent.Task).RootElement.GetProperty("payload");
        var error = Assert.Single(payload.EnumerateArray());
        Assert.Equal("Field 'start' - Length is too long", error.GetProperty("message").GetString());
        Assert.Equal("length", Assert.Single(error.GetProperty("extensions").GetProperty("memberNames").EnumerateArray()).GetString());
    }

    private class StartArgs
    {
        [Range(1, 10, ErrorMessage = "Length is too long")]
        public int Length { get; set; } = 1;
    }

    private static Mock<HttpContext> SetupMockHttpContext()
    {
        var chatService = new TestChatService();
        var schemaContext = new TestQueryContext();
        var schema = SchemaBuilder.FromObject<TestQueryContext>();
        schema.Subscription().AddFrom<TestSubscription>();
        var httpContext = new Mock<HttpContext>();
        var servicesMock = new Mock<IServiceProvider>();
        servicesMock.Setup(sp => sp.GetService(typeof(SchemaProvider<TestQueryContext>))).Returns(schema);
        servicesMock.Setup(sp => sp.GetService(typeof(TestQueryContext))).Returns(schemaContext);
        servicesMock.Setup(sp => sp.GetService(typeof(TestChatService))).Returns(chatService);
        httpContext.Setup(c => c.RequestServices).Returns(servicesMock.Object);
        return httpContext;
    }
}
