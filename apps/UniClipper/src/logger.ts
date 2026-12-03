// Frontend logging utility for UniClipper
// Logs to console/localStorage and forwards a serializable copy to the main
// process for the durable uniclipper-debug.log evidence file.

class Logger {
    private static instance: Logger;
    private storageKey = "uniclipper_logs";
    private maxLogs = 500; // Keep last 500 logs in storage

    private constructor() {
        this.cleanOldLogs();
    }

    static getInstance(): Logger {
        if (!Logger.instance) {
            Logger.instance = new Logger();
        }
        return Logger.instance;
    }

    private cleanOldLogs() {
        try {
            const logs = this.getLogs();
            if (logs.length > this.maxLogs) {
                const recentLogs = logs.slice(-this.maxLogs);
                localStorage.setItem(this.storageKey, JSON.stringify(recentLogs));
            }
        } catch (e) {
            console.error("Failed to trim stored renderer logs", e);
        }
    }

    private getLogs(): any[] {
        try {
            const data = localStorage.getItem(this.storageKey);
            const parsed: unknown = data ? JSON.parse(data) : [];
            return Array.isArray(parsed) ? parsed : [];
        } catch {
            return [];
        }
    }

    private persistLog(timestamp: string, level: string, message: string, data?: any) {
        const logs = this.getLogs();
        logs.push({ timestamp, level, message, data });
        for (let keep = Math.min(this.maxLogs, logs.length); keep > 0; keep = Math.floor(keep / 2)) {
            try {
                localStorage.setItem(this.storageKey, JSON.stringify(logs.slice(-keep)));
                return;
            } catch (e) {
                if (!(e instanceof DOMException && e.name === "QuotaExceededError")) {
                    console.error("Failed to store renderer log", e);
                    return;
                }
            }
        }
        console.error("Renderer log not stored: storage quota exceeded");
    }

    log(level: "INFO" | "WARN" | "ERROR" | "DEBUG", message: string, data?: any) {
        const timestamp = new Date().toISOString();
        const logEntry = `[${timestamp}] [${level}] ${message}`;

        let serializableData = data;
        try {
            serializableData = JSON.parse(JSON.stringify(data, (_key, value) => {
                if (value instanceof Error) {
                    return { name: value.name, message: value.message, stack: value.stack };
                }
                return value;
            }));
        } catch (_) {
            serializableData = String(data);
        }

        // Persist to storage
        this.persistLog(timestamp, level, message, serializableData);

        try {
            window.electronAPI?.writeLog({ timestamp, level, message, data: serializableData });
        } catch (error) {
            console.error('Failed to forward renderer log to main process', error);
        }

        // Console output with color
        switch (level) {
            case "ERROR":
                console.error(logEntry, data || "");
                break;
            case "WARN":
                console.warn(logEntry, data || "");
                break;
            case "DEBUG":
                console.log("%c" + logEntry, "color: #888", data || "");
                break;
            default:
                console.log(logEntry, data || "");
        }
    }

    info(message: string, data?: any) {
        this.log("INFO", message, data);
    }

    warn(message: string, data?: any) {
        this.log("WARN", message, data);
    }

    error(message: string, data?: any) {
        this.log("ERROR", message, data);
    }

    debug(message: string, data?: any) {
        this.log("DEBUG", message, data);
    }

    // Export logs for debugging
    exportLogs(): string {
        try {
            const logs = this.getLogs();
            return logs.map(l => `[${l.timestamp}] [${l.level}] ${l.message}${l.data ? ` ${JSON.stringify(l.data)}` : ""}`).join("\n");
        } catch {
            return "Failed to export logs";
        }
    }

    // Clear logs
    clearLogs() {
        try {
            localStorage.removeItem(this.storageKey);
        } catch (e) {
            console.error("Failed to clear logs", e);
        }
    }
}

export const logger = Logger.getInstance();
