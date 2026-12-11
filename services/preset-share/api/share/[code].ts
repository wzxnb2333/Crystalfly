import { SHARE_CODE_PATTERN, renderSharePage } from "../../src/core.js";
import { pathCode } from "../../src/http.js";
import { PresetService } from "../../src/preset-service.js";
import { RedisPresetStore } from "../../src/redis-store.js";

let cachedService: PresetService | null = null;

function getService(): PresetService {
    return (cachedService ??= new PresetService(new RedisPresetStore()));
}

async function handler(request: Request): Promise<Response> {
    const code = pathCode(request);
    if (request.method !== "GET" || code === null || !SHARE_CODE_PATTERN.test(code)) {
        return new Response("Not found", { status: 404 });
    }

    try {
        const preset = await getService().get(code);
        if (preset === null) {
            return new Response("Not found", { status: 404 });
        }

        return new Response(renderSharePage(code, preset), {
            headers: {
                "Content-Type": "text/html; charset=utf-8",
                "Cache-Control": "no-store",
                "X-Content-Type-Options": "nosniff",
            },
        });
    } catch (error) {
        console.error(error);
        return new Response("分享存储暂时不可用，请稍后重试。", {
            status: 503,
            headers: { "Content-Type": "text/plain; charset=utf-8", "Cache-Control": "no-store" },
        });
    }
}

export default { fetch: handler };
