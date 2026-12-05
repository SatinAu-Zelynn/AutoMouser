namespace AutoMouser.Core.Exceptions;

public class MinerException : Exception
{
    public MinerException(string message = "Unknown miner error", Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed class ExitRequestException : MinerException
{
    public ExitRequestException() : base("Application was requested to exit") { }
}

public sealed class ReloadRequestException : MinerException
{
    public ReloadRequestException() : base("Application was requested to reload entirely") { }
}

public class RequestException : MinerException
{
    public RequestException(string message = "Unknown error during request", Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed class RequestInvalidException : RequestException
{
    public RequestInvalidException() : base("Request became invalid during its retry loop") { }
}

public sealed class WebsocketClosedException : RequestException
{
    public bool Received { get; }

    public WebsocketClosedException(string message = "Websocket has been closed", bool received = false)
        : base(message)
    {
        Received = received;
    }
}

public class LoginException : RequestException
{
    public LoginException(string message = "Unknown error during login", Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed class CaptchaRequiredException : LoginException
{
    public CaptchaRequiredException() : base("Captcha is required") { }
}

public sealed class GqlException : RequestException
{
    public GqlException(string message) : base(message) { }
}
