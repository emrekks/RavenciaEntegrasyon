import { TextWithContact } from '../shared/platform-contact'
import { forgottenPasswordMessage, noWorkspaceMessage } from './no-workspace'

/** A sign-in message; one that sends the person to whoever runs the panel also says how to reach them. */
export function SignInError({ text }: { text: string }) {
  return text === noWorkspaceMessage || text === forgottenPasswordMessage ? <TextWithContact text={text} /> : <>{text}</>
}
