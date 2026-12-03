using RudderStack.AI;

// Touches every public entry point of the packages; add each new one here.
Console.WriteLine(string.Join(
    ' ',
    RudderStackAI.LibraryName,
    RudderStackAI.Version,
    RudderStackAI.SpecVersion,
    RudderStackAI.SystemAnonymousId));
