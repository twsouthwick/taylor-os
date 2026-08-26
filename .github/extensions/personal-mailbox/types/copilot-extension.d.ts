declare module "@github/copilot-sdk/extension" {
  export interface CommandContext {
    args?: string;
  }

  export interface CommandDefinition {
    name: string;
    description: string;
    handler: (context: CommandContext) => unknown | Promise<unknown>;
  }

  export interface ToolDefinition {
    name: string;
    description: string;
    parameters: Record<string, unknown>;
    defer?: "always" | "never";
    skipPermission?: boolean;
    handler: (args: Record<string, unknown>) => unknown | Promise<unknown>;
  }

  export interface ExtensionSession {
    log: (message: string, options?: { level?: "debug" | "info" | "warn" | "error" }) => Promise<void>;
    on: (eventName: string, handler: (event: { data?: Record<string, unknown> }) => void) => void;
  }

  export function joinSession(options: {
    commands?: CommandDefinition[];
    tools?: ToolDefinition[];
  }): Promise<ExtensionSession>;
}
