namespace LeaseGateLite.App;

public interface IAccessibilityAnnouncer
{
	void Announce(string message);
}

public sealed class MauiAccessibilityAnnouncer : IAccessibilityAnnouncer
{
	public void Announce(string message)
	{
		if (string.IsNullOrWhiteSpace(message))
		{
			return;
		}

		try
		{
			SemanticScreenReader.Default.Announce(message);
		}
		catch
		{
			// Ignore announcement failures when no assistive-technology host is attached.
		}
	}
}
