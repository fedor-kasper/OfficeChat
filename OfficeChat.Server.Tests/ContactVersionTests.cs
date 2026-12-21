using OfficeChat.Models;

namespace OfficeChat.Server.Tests;

public class ContactVersionTests
{
    [Fact]
    public void Open_contact_tracks_new_version_without_repeated_notifications()
    {
        var peer = new Peer { Id = Guid.NewGuid(), LanOnline = true };
        var contact = Contact.For(peer);
        var versions = new List<string>();
        contact.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Contact.VersionText)) versions.Add(contact.VersionText);
        };

        Assert.Empty(contact.VersionText);
        peer.AppVersion = "1.1.81.0";
        peer.AppVersion = "1.1.81.0";
        peer.AppVersion = "1.1.83";
        peer.LanOnline = false;
        Assert.Equal(new[] { "v1.1.81", "v1.1.83", "" }, versions);
    }

    [Fact]
    public void Only_show_valid_versions_reported_by_a_local_peer()
    {
        Assert.Empty(Contact.Everyone().VersionText);
        var peer = new Peer { Id = Guid.NewGuid(), ServerOnline = true, AppVersion = "1.2.3.4" };
        var contact = Contact.For(peer);
        Assert.Empty(contact.VersionText);
        peer.LanOnline = true;
        Assert.Equal("v1.2.3.4", contact.VersionText);
        peer.AppVersion = "not a version";
        Assert.Empty(contact.VersionText);
    }
}
