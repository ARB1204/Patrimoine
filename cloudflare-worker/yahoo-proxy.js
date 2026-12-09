// Cloudflare Worker — Personal CORS Proxy for Yahoo Finance (Patrimoine PWA)
// Free tier: 100,000 requests/day. Deploy at https://dash.cloudflare.com -> Workers & Pages -> Create Worker.
export default {
  async fetch(request) {
    const cors = {
      "Access-Control-Allow-Origin": "*",
      "Access-Control-Allow-Methods": "GET, OPTIONS",
      "Access-Control-Allow-Headers": "Content-Type",
      "Content-Type": "application/json; charset=utf-8"
    };
    if (request.method === "OPTIONS") return new Response(null, { headers: cors });

    const url = new URL(request.url);
    const ua = { "User-Agent": "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7)" };

    if (url.pathname === "/quote") {
      const sym = url.searchParams.get("symbol");
      if (!sym) return new Response(JSON.stringify({ error: "Missing symbol" }), { status: 400, headers: cors });
      const target = `https://query1.finance.yahoo.com/v8/finance/chart/${encodeURIComponent(sym)}?range=5d&interval=1d`;
      const resp = await fetch(target, { headers: ua });
      return new Response(await resp.text(), { status: resp.status, headers: cors });
    }

    if (url.pathname === "/search") {
      const q = url.searchParams.get("q");
      if (!q) return new Response(JSON.stringify({ error: "Missing q" }), { status: 400, headers: cors });
      const target = `https://query1.finance.yahoo.com/v1/finance/search?q=${encodeURIComponent(q)}&quotesCount=6&newsCount=0`;
      const resp = await fetch(target, { headers: ua });
      return new Response(await resp.text(), { status: resp.status, headers: cors });
    }

    return new Response(JSON.stringify({ ok: true, endpoints: ["/quote?symbol=TRI.TO", "/search?q=CA8849038085"] }), { headers: cors });
  }
};
