using Quibbon.Incidents;
using Quibbon.Metrics;
using Quibbon.Platform;

namespace Quibbon.Rules;

/// <summary>A website that is down for a reason that the rules can name for sure, so there is nothing to find out.</summary>
/// <param name="Summary">For somebody who is not an expert.</param>
/// <param name="Todo">What a person does about it.</param>
public sealed record KnownOutage(string Summary, string Cause, string Todo)
{
    /// <param name="stopped">The service of the website, if that has stopped. It is a problem of its own.</param>
    /// <returns>Null: the reason has to be looked for.</returns>
    public static KnownOutage? Of(WebsiteStatus site, string? stopped)
    {
        var host = Uri.TryCreate(site.Url, UriKind.Absolute, out var url) ? url.Host : site.Name;
        var plain = site.Failure switch
        {
            WebsiteFailure.NameNotFound => new KnownOutage($"The name {host} cannot be found, so nobody reaches the website.", "DNS has no address for this name. The domain may have expired, or its DNS entry is gone.", "Check the domain and its DNS entry at the company where it is registered."),
            WebsiteFailure.CertificateExpired => new KnownOutage($"The certificate of {host} is not valid today, so browsers warn visitors or refuse to open the website.", "Its dates do not include today. Most often it has expired and was not renewed.", $"Renew the certificate of {host}, and make sure that the web server has loaded the new one."),
            WebsiteFailure.CertificateOfAnother => new KnownOutage($"The web server shows a certificate that is not for {host}, so browsers refuse to open the website.", "The certificate names other websites.", $"Give the web server a certificate that names {host}, or correct the settings of this website there."),
            _ => null,
        };
        if (site.IsElsewhere == true)
        {
            return new KnownOutage($"This website is hosted elsewhere, so nothing on the server that watches it can fix it. {plain?.Summary ?? "It is down or too slow there."}",
                $"The name {host} leads to the address of another machine.{(plain is null ? "" : $" {plain.Cause}")}",
                $"{plain?.Todo ?? "Ask whoever hosts the website."} If this address belongs to a proxy or load balancer in front of the server, set `behindProxy` for the website in the settings.");
        }

        return plain ?? (stopped is null ? null : new KnownOutage($"The {ServiceNames.Describe(stopped)}, which serves this website, does not run.", "The website cannot answer without it. That it stopped is a problem of its own in the list, where the cause is looked for.", $"Look at the problem of the {ServiceNames.Describe(stopped)}."));
    }

    public Diagnosis Explain(string howOften) => new($"{Summary} {howOften}", $"{Cause} The rules of Quibbon recognised this, so no AI was needed.", "medium") { Steps = [new ManualStep(Todo, "")] };
}
