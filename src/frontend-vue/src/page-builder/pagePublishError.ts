/** The server's reason for refusing a page (PageDocumentError in the backend). */
export interface PageDocumentError {
  Code?: string
  Message?: string
  ElementId?: string | null
  ElementName?: string | null
  ElementType?: string | null
  Value?: string | null
}

type Translate = (key: string, params: Record<string, unknown>, fallback: string) => string

// {element} is the element as the editor lists it, {value} what was refused or the limit.
const TEXTS: Record<string, string> = {
  RepeatSourceMissing: '{element} needs a data source.',
  RepeatSource: '{element} uses the data source "{value}", which this page does not allow.',
  RepeatMaxItems: '{element}: the maximum number of items must be between 1 and 100.',
  Action: '{element} uses the action "{value}", which this page does not allow.',
  ElementType: '{element} is not allowed on this page. Remove or replace it.',
  DuplicateId: '{element} has the same internal ID as another element. Delete it and add it again.',
  UnsafeName: 'The name "{value}" is reserved. Give the element another name.',
  ElementCode: 'The code of {element} is too long (at most {value} characters).',
  PageCode: 'The code of the page is too long (at most {value} characters).',
  VisualHtml: '{element} needs HTML of at most {value} characters.',
  VisualCss: 'The CSS of {element} is too long (at most {value} characters).',
  TooDeep: 'The page is nested too deeply (at most {value} levels).',
  TooManyElements: 'The page has too many elements (at most {value}).',
  SchemaVersion: 'This page was saved by another version of the page editor. Open it in the editor and save it again.',
  CompositionMissing: 'The page uses a composition that no longer exists in this version ({value}).',
  CompositionCycle: 'The compositions of this page contain each other in a circle.',
}

const GUID = /^[0-9a-f]{8}(-?[0-9a-f]{4}){3}-?[0-9a-f]{12}$/i

/** `"providers" (Repeat)`: name and type as in the editor's structure, without an internal ID. */
function elementLabel({ ElementId, ElementName, ElementType }: PageDocumentError, t: Translate): string {
  const type = ElementType ?? ''
  const key = type === 'modgud-brand-header'
    ? 'modgud.pageBuilder.brandHeader'
    : `coar.pageBuilder.type.${type.replace(/-(\w)/g, (_, letter: string) => letter.toUpperCase())}`
  const typeLabel = t(key, {}, type)
  const name = ElementName || (ElementId && !GUID.test(ElementId) ? ElementId : '')
  if (!name) return typeLabel
  return name === typeLabel
    ? t('admin.customization.pages.refused.named', { name }, '"{name}"')
    : t('admin.customization.pages.refused.namedType', { name, type: typeLabel }, '"{name}" ({type})')
}

/** Why the server refused the page, in the author's language; its own English text where we have none. */
export function pagePublishErrorText(error: PageDocumentError, t: Translate): string | undefined {
  const reason = error.Code?.startsWith('Page.') ? error.Code.slice('Page.'.length) : undefined
  if (!reason) return error.Message
  const text = TEXTS[reason]
  if (!text)
    return t('admin.customization.pages.refused.other', { detail: error.Message ?? '' }, 'The page cannot be published: {detail}')
  return t(`admin.customization.pages.refused.${reason}`,
    { element: elementLabel(error, t), value: error.Value ?? '' }, text)
}
