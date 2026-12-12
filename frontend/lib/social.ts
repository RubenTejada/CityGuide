// The portal's own social accounts, and the links a visitor shares a page with.
//
// Both are here rather than in `seo.ts` because they are the same handful of
// facts seen from two sides: the profiles the site links to and declares as
// `sameAs`, and the networks a page is sent to. Nothing here fetches.

export type SocialNetwork = "facebook" | "instagram";

export type SocialAccount = {
  network: SocialNetwork;
  /** Shown as the accessible name of the footer link. */
  label: string;
  url: string;
};

/**
 * The accounts the portal publishes to. They are also what the Organization
 * JSON-LD declares as `sameAs`, which is how a search engine ties the site and
 * the profiles together — so a handle that changes has to change here.
 */
export const SOCIAL_ACCOUNTS: SocialAccount[] = [
  {
    network: "facebook",
    label: "Facebook",
    url: "https://www.facebook.com/quehacerrdoficial",
  },
  {
    network: "instagram",
    label: "Instagram",
    url: "https://www.instagram.com/quehacerrdoficial",
  },
];

export type InstagramProfile = { handle: string; url: string };

/** Path segments of instagram.com that name a post, a reel or a story rather
 * than an account — the same list the agent's `InstagramFeeds` refuses. */
const NOT_AN_ACCOUNT = new Set([
  "p", "reel", "reels", "stories", "explore", "tv", "s", "accounts", "direct", "about",
]);

/**
 * The Instagram account a value names, or null when it names none. A place's
 * "instagram" field holds whatever the editor typed — a bare handle, "@cuenta"
 * or the address of the profile — and the agent reads all three
 * (`InstagramFeeds.HandleOf`), so the page has to as well. Anything else (a
 * real site, a single post) is not a profile and gets no link.
 */
export function instagramProfile(
  value: string | null | undefined,
): InstagramProfile | null {
  let candidate = (value ?? "").trim();
  if (!candidate) return null;

  if (candidate.includes("/")) {
    let url: URL;
    try {
      url = new URL(candidate.includes("://") ? candidate : `https://${candidate}`);
    } catch {
      return null;
    }
    const host = url.hostname.toLowerCase().replace(/^www\./, "");
    if (host !== "instagram.com" && host !== "instagr.am") return null;
    candidate = url.pathname.split("/").filter(Boolean)[0] ?? "";
    if (NOT_AN_ACCOUNT.has(candidate.toLowerCase())) return null;
  }

  const handle = candidate.replace(/^@/, "").toLowerCase();
  return /^[a-z0-9._]{1,30}$/.test(handle)
    ? { handle, url: `https://www.instagram.com/${handle}/` }
    : null;
}

export type ShareTarget = {
  id: "whatsapp" | "facebook" | "x" | "telegram";
  href: string;
};

/**
 * Where a page can be sent through a link. Instagram is absent from this list
 * because it publishes no share URL — a button for it would only open the app
 * on an empty composer; it is reached, like Threads or Messenger, through the
 * phone's own share sheet, which `ShareButtons` offers where the browser has
 * one (`navigator.share`).
 */
export function shareTargets(url: string, title: string): ShareTarget[] {
  const text = encodeURIComponent(`${title} — ${url}`);
  const link = encodeURIComponent(url);
  return [
    { id: "whatsapp", href: `https://wa.me/?text=${text}` },
    {
      id: "facebook",
      href: `https://www.facebook.com/sharer/sharer.php?u=${link}`,
    },
    {
      id: "x",
      href: `https://twitter.com/intent/tweet?url=${link}&text=${encodeURIComponent(title)}`,
    },
    {
      id: "telegram",
      href: `https://t.me/share/url?url=${link}&text=${encodeURIComponent(title)}`,
    },
  ];
}
