using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Federation.Configuration;

/// <summary>A direct owner's non-cacheable permission probe. No viewer identity in the body.</summary>
public sealed record NativeAccessCheck(Guid ItemId, Guid? MediaSourceId, string Purpose);

public enum PrivacyVisibility { All, Selected, None }

public enum ViewerReporting { Named, Anonymous, Off }

/// <summary>Owner-side restrictions. Missing XML elements retain the pre-privacy choices.</summary>
public sealed class FriendPrivacy
{
    public Guid Revision { get; set; } = Guid.NewGuid();

    public PrivacyVisibility UserVisibility { get; set; }

    public List<Guid> UserIds { get; set; } = new();

    public PrivacyVisibility FriendVisibility { get; set; }

    public List<string> FriendIds { get; set; } = new();

    public ViewerReporting ViewerReports { get; set; }

    public bool ShareFavorites { get; set; } = true;

    public bool SharePopular { get; set; } = true;

    public DateTime? ExpiresUtc { get; set; }

    public List<LibraryExpiration> LibraryExpirations { get; set; } = new();
}

public sealed class LibraryExpiration
{
    public Guid LibraryId { get; set; }

    public DateTime ExpiresUtc { get; set; }
}
