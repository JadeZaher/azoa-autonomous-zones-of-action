import { createRealInputSource, type InputSource } from "../io/input.js";
import { AzoaCliError } from "../errors.js";
import { runAdminsCreate, type CommonOptions, type CreateAdminResponse } from "./admins.js";

/** Platform operator roles `operator create` may grant; node-owner and custom roles stay on `admins create`. */
export const OPERATOR_ROLES = ["custody-operator"] as const;
export type OperatorRole = (typeof OPERATOR_ROLES)[number];

/** Refuses any role outside {@link OPERATOR_ROLES} before a network call. */
export function assertOperatorRole(role: string): asserts role is OperatorRole {
  if (!(OPERATOR_ROLES as readonly string[]).includes(role)) {
    throw AzoaCliError.usage(`Role '${role}' is not a platform operator role. Allowed: ${OPERATOR_ROLES.join(", ")}.`);
  }
}

/** Creates a platform operator account through the normal admin enrollment (creator gets the one-time token). */
export async function runOperatorCreate(
  args: { username: string; displayName: string; role: string },
  options: CommonOptions,
  input: InputSource = createRealInputSource(),
): Promise<CreateAdminResponse> {
  assertOperatorRole(args.role);
  return runAdminsCreate({ username: args.username, displayName: args.displayName, roleIds: [args.role] }, options, input);
}
